using System.Text;

namespace ControlPlane.Api.Features.Remediation;

public readonly record struct TruncationResult(string? Preview, bool Truncated, long TotalBytes);

/// <summary>
/// UTF-8 rune-safe head/tail truncation for bounded stdout/stderr previews
/// persisted in PostgreSQL (fast UI + MCP inspection) while the FULL logs live
/// in the archive store (SeaweedFS S3 / local disk PVC).
///
/// Layout when truncated: first 16 KiB (trimmed back to a codepoint boundary)
/// + a marker line naming the omitted byte count + last 48 KiB (trimmed forward
/// to the next codepoint boundary) — never more than ~64 KiB + the marker.
/// </summary>
public static class ScriptOutputTruncator
{
    /// <summary>Full preview budget: 16 KiB head + 48 KiB tail.</summary>
    public const int MaxPreviewBytes = 65_536;

    public const int DefaultHeadBytes = 16_384;
    public const int DefaultTailBytes = 49_152;

    public static TruncationResult Truncate(
        byte[] utf8,
        int headBytes = DefaultHeadBytes,
        int tailBytes = DefaultTailBytes)
    {
        ArgumentNullException.ThrowIfNull(utf8);

        if (utf8.Length <= headBytes + tailBytes)
        {
            return new TruncationResult(utf8.Length == 0 ? null : Encoding.UTF8.GetString(utf8), false, utf8.Length);
        }

        // Head: first headBytes, trimmed BACK to the start of the codepoint so a
        // split multi-byte rune is never emitted.
        var headEnd = headBytes;
        while (headEnd > 0 && IsUtf8Continuation(utf8, headEnd))
        {
            headEnd--;
        }

        // Tail: last tailBytes, trimmed FORWARD to the next codepoint start.
        var tailStart = utf8.Length - tailBytes;
        while (tailStart < utf8.Length && IsUtf8Continuation(utf8, tailStart))
        {
            tailStart++;
        }

        var omitted = (long)(tailStart - headEnd);
        var marker = Encoding.UTF8.GetBytes(
            $"\n... [truncated {omitted} bytes; download the full log archive] ...\n");

        var preview = new byte[headEnd + marker.Length + (utf8.Length - tailStart)];
        Buffer.BlockCopy(utf8, 0, preview, 0, headEnd);
        Buffer.BlockCopy(marker, 0, preview, headEnd, marker.Length);
        Buffer.BlockCopy(utf8, tailStart, preview, headEnd + marker.Length, utf8.Length - tailStart);

        return new TruncationResult(Encoding.UTF8.GetString(preview), true, utf8.Length);
    }

    public static TruncationResult Truncate(string? text, int headBytes = DefaultHeadBytes, int tailBytes = DefaultTailBytes)
    {
        if (string.IsNullOrEmpty(text))
        {
            return new TruncationResult(null, false, 0);
        }

        return Truncate(Encoding.UTF8.GetBytes(text), headBytes, tailBytes);
    }

    /// <summary>
    /// True when the byte at <paramref name="index"/> is a UTF-8 continuation
    /// byte (0b10xxxxxx), i.e. the codepoint containing it started earlier.
    /// </summary>
    /// <remarks>
    /// Position-independent like <c>BoundedOutputAccumulator.IsContinuation</c>:
    /// current call sites never probe index 0, but the predicate must not carry
    /// a positional guard (that made the accumulator's tail trim dead code at
    /// index 0 — the round-2 review blocker).
    /// </remarks>
    private static bool IsUtf8Continuation(byte[] data, int index) =>
        index >= 0 && index < data.Length && (data[index] & 0xC0) == 0x80;

    /// <summary>
    /// Returns the length of <paramref name="data"/> truncated so it ends on a
    /// UTF-8 codepoint boundary. A trailing codepoint cut off by the head budget
    /// (lead byte present, continuation bytes truncated) is dropped entirely;
    /// complete trailing codepoints are kept. Stray continuation bytes and
    /// invalid lead bytes (0xFE/0xFF) are treated as single-byte best effort —
    /// the decoder emits U+FFFD for genuinely invalid input either way.
    /// </summary>
    internal static int TrimIncompleteTrailingCodepoint(byte[] data)
    {
        var end = data.Length;
        if (end == 0)
        {
            return 0;
        }

        // Walk back over continuation bytes (10xxxxxx) to the trailing
        // codepoint's lead byte.
        var start = end - 1;
        while (start > 0 && (data[start] & 0xC0) == 0x80)
        {
            start--;
        }

        var lead = data[start];
        int expectedLength;
        if (lead < 0x80)
        {
            expectedLength = 1; // ASCII
        }
        else if ((lead & 0xE0) == 0xC0)
        {
            expectedLength = 2; // 110xxxxx
        }
        else if ((lead & 0xF0) == 0xE0)
        {
            expectedLength = 3; // 1110xxxx
        }
        else if ((lead & 0xF8) == 0xF0)
        {
            expectedLength = 4; // 11110xxx
        }
        else
        {
            expectedLength = 1; // stray continuation or invalid lead: best effort
        }

        var available = end - start;
        return available >= expectedLength ? end : start;
    }
}

/// <summary>
/// Bounded in-memory accumulator for streamed script output: keeps the first
/// headBytes and a rolling last-tailBytes window plus the exact total byte
/// count, so a 500 MiB script log never materializes in pod RAM. Used by the
/// execution dispatcher (polled lines) and the log upload endpoint (decompressed
/// stream) to build the 64 KiB preview without buffering the whole log.
/// </summary>
public sealed class BoundedOutputAccumulator
{
    private readonly List<byte> _head = new();
    private readonly Queue<byte> _tail = new();
    private readonly object _gate = new();

    private readonly int _headBytes;
    private readonly int _tailBytes;
    private long _totalBytes;
    private bool _headComplete;

    public BoundedOutputAccumulator(int headBytes = ScriptOutputTruncator.DefaultHeadBytes, int tailBytes = ScriptOutputTruncator.DefaultTailBytes)
    {
        _headBytes = Math.Max(0, headBytes);
        _tailBytes = Math.Max(0, tailBytes);
    }

    public long TotalBytes
    {
        get { lock (_gate) return _totalBytes; }
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            _totalBytes += data.Length;

            if (!_headComplete)
            {
                var room = _headBytes - _head.Count;
                if (room >= data.Length)
                {
                    _head.AddRange(data.ToArray());
                    data = ReadOnlySpan<byte>.Empty;
                }
                else if (room > 0)
                {
                    _head.AddRange(data[..room].ToArray());
                    data = data[room..];
                }

                if (_head.Count >= _headBytes)
                {
                    _headComplete = true;
                }
            }

            // Only bytes BEYOND the head window reach the tail queue, so
            // head + tail never double-count a byte.
            if (_tailBytes > 0 && data.Length > 0)
            {
                foreach (var b in data)
                {
                    _tail.Enqueue(b);
                    while (_tail.Count > _tailBytes)
                    {
                        _tail.Dequeue();
                    }
                }
            }
        }
    }

    public void AppendLine(string line) =>
        Append(Encoding.UTF8.GetBytes(line + "\n"));

    /// <summary>
    /// Builds the preview: full text when every byte was retained (total within
    /// the head+tail budget), else rune-safe head + truncation marker +
    /// rune-safe tail (same boundary contract as
    /// <see cref="ScriptOutputTruncator.Truncate"/>).
    /// </summary>
    public TruncationResult BuildPreview()
    {
        lock (_gate)
        {
            var total = _totalBytes;

            if (total == 0)
            {
                return new TruncationResult(null, false, 0);
            }

            if (total <= (long)_headBytes + _tailBytes)
            {
                // Every byte was retained: head buffer holds the first
                // min(total, headBytes) bytes, the tail queue holds the rest.
                var headBytes = _head.ToArray();
                var headCount = (int)Math.Min(total, (long)headBytes.Length);
                var tailCount = (int)(total - headCount);

                var all = new byte[total];
                Buffer.BlockCopy(headBytes, 0, all, 0, headCount);
                if (tailCount > 0)
                {
                    var tailBytes = _tail.ToArray();
                    // The tail queue holds exactly the last tailBytes bytes; the
                    // retained remainder lives in its leading bytes.
                    var tailOffset = Math.Max(0, tailBytes.Length - tailCount);
                    Buffer.BlockCopy(tailBytes, tailOffset, all, headCount, tailCount);
                }

                return new TruncationResult(Encoding.UTF8.GetString(all), false, total);
            }

            var headBytesAll = _head.ToArray();
            var tailBytesAll = _tail.ToArray();

            // Trim the head back to a codepoint boundary (never emit a split rune):
            // the head buffer can end MID-codepoint because the stream continued
            // past the head budget, and the cut position is the buffer's own end
            // (there is no byte at index Length to inspect). Drop the trailing
            // incomplete sequence entirely.
            var headEnd = ScriptOutputTruncator.TrimIncompleteTrailingCodepoint(headBytesAll);

            // Trim the tail forward to the next codepoint start.
            var tailStart = 0;
            while (tailStart < tailBytesAll.Length && IsContinuation(tailBytesAll, tailStart))
            {
                tailStart++;
            }

            var head = headBytesAll[..headEnd];
            var tail = tailBytesAll[tailStart..];

            var omitted = total - (long)head.Length - tail.Length;
            if (omitted < 0) omitted = 0;

            var marker = Encoding.UTF8.GetBytes(
                $"\n... [truncated {omitted} bytes; download the full log archive] ...\n");

            var preview = new byte[head.Length + marker.Length + tail.Length];
            Buffer.BlockCopy(head, 0, preview, 0, head.Length);
            Buffer.BlockCopy(marker, 0, preview, head.Length, marker.Length);
            Buffer.BlockCopy(tail, 0, preview, head.Length + marker.Length, tail.Length);

            return new TruncationResult(Encoding.UTF8.GetString(preview), true, total);
        }
    }

    /// <summary>
    /// True when the byte at <paramref name="index"/> is a UTF-8 continuation
    /// byte (0b10xxxxxx). POSITION-INDEPENDENT by contract: the accumulator's
    /// tail scan starts at index 0, and an `index > 0` guard there would make
    /// the boundary trim dead code at the window start (split runes would then
    /// decode as U+FFFD) — the exact twin of the head-boundary bug fixed in
    /// round 1. Never re-introduce a positional guard in this predicate.
    /// </summary>
    private static bool IsContinuation(byte[] data, int index) =>
        index >= 0 && index < data.Length && (data[index] & 0xC0) == 0x80;

}
