using System.IO.Compression;
using System.Text.Json;

namespace ControlPlane.Api.Features.SecurityAudit;

/// <summary>
/// Deterministic server-side CycloneDX merger for the chunked SBOM collector.
///
/// Combines the latest successful per-chunk payloads (HostSbomChunk.ContentGzip,
/// IsLatestForChunk) of one run into a single CycloneDX JSON document that
/// replaces HostSbom.ContentGzip. Guarantees:
///  - Gzip-bomb guard: every chunk inflates under MaxUncompressedBytes and the
///    merged document is bounded by the same ceiling.
///  - Deterministic component deduplication: key = purl when present, else
///    bom-ref, else (type, group, name, version); components sorted canonically
///    by key (ordinal), first-wins per chunk order (chunks supplied sorted by
///    ChunkId), so merging the same set of chunks always yields byte-identical
///    component arrays.
///  - Deterministic metadata: timestamp (caller-provided, second precision),
///    tools preserving the syft version, and homelab:* properties recording
///    the run id, chunk tallies, and overall status.
///  - A crash/timeout in chunk N never discards chunks 1..N-1: the merger only
///    consumes payloads that were already persisted per chunk.
///  - MEMORY-BOUNDED: payloads are consumed LAZILY one chunk at a time
///    (<see cref="MergeStreamedAsync"/> + <see cref="MergeChunkSource"/>), the
///    merged document is serialized with a streaming Utf8JsonWriter directly
///    into the gzip stream (no intermediate DOM or full-document buffer), and
///    malformed chunk JSON surfaces as InvalidDataException (never a raw
///    JsonException / InvalidOperationException 500).
/// </summary>
public static class CycloneDxMerger
{
    /// <summary>One chunk payload to merge (gzip bytes + chunk slug for ordering/telemetry).</summary>
    public sealed record MergeChunk(string ChunkId, byte[] ContentGzip);

    /// <summary>Merge bounds + deterministic metadata inputs.</summary>
    public sealed record MergeOptions(
        long MaxUncompressedBytes,
        Guid RunId,
        int ChunksCompleted,
        int ChunksTotal,
        string OverallStatus,
        string? SyftVersion,
        DateTimeOffset Timestamp);

    /// <summary>Merged artifact: gzipped CycloneDX document + counts.</summary>
    public sealed record MergeResult(byte[] ContentGzip, long UncompressedBytes, int ComponentCount);

    /// <summary>
    /// Lazily supplies chunk payloads in deterministic (sorted ChunkId) order.
    /// The merger fetches ONE payload at a time via <see cref="FetchAsync"/>, so
    /// peak memory stays ~1 chunk payload + the deduped component set instead of
    /// every chunk blob at once.
    /// </summary>
    public class MergeChunkSource
    {
        private readonly Func<string, CancellationToken, Task<byte[]>> _fetch;
        private readonly IReadOnlyList<string> _chunkIds;

        public MergeChunkSource(
            Func<string, CancellationToken, Task<byte[]>> fetch,
            IReadOnlyList<string> chunkIds)
        {
            _fetch = fetch;
            _chunkIds = chunkIds;
        }

        public IReadOnlyList<string> ChunkIds => _chunkIds;

        public Task<byte[]> FetchAsync(string chunkId, CancellationToken ct) => _fetch(chunkId, ct);
    }

    /// <summary>
    /// Merges the supplied chunk payloads (caller supplies them SORTED by ChunkId
    /// for determinism) into one CycloneDX document. Throws InvalidDataException
    /// when a chunk exceeds the inflated cap, is not gzip, is not valid JSON, or
    /// is not a valid CycloneDX document — the caller surfaces that as a
    /// chunk-level failure without corrupting the stored SBOM.
    /// </summary>
    public static MergeResult Merge(IReadOnlyList<MergeChunk> chunks, MergeOptions options)
    {
        var source = new ListMergeChunkSource(chunks);
        return MergeStreamedAsync(source, options, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Memory-bounded merge over a lazy chunk source: decompresses + parses one
    /// chunk at a time, accumulates only the deduped component elements, then
    /// streams the merged document through Utf8JsonWriter directly into the gzip
    /// output (no full-document DOM/buffer). Synchronous-compatible via
    /// <see cref="Merge"/> for callers with payloads already in memory.
    /// </summary>
    public static async Task<MergeResult> MergeStreamedAsync(
        MergeChunkSource source,
        MergeOptions options,
        CancellationToken ct = default)
    {
        var components = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        string? specVersion = null;
        long totalUncompressed = 0;

        foreach (var chunkId in source.ChunkIds)
        {
            ct.ThrowIfCancellationRequested();

            var gzipBytes = await source.FetchAsync(chunkId, ct);
            var json = DecompressWithCap(gzipBytes, options.MaxUncompressedBytes, chunkId);
            totalUncompressed += json.LongLength;
            if (totalUncompressed > options.MaxUncompressedBytes)
            {
                throw new InvalidDataException(
                    $"Merged SBOM inflates beyond {options.MaxUncompressedBytes} bytes (gzip bomb protection).");
            }

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(json);
            }
            catch (JsonException ex)
            {
                // Malformed chunk JSON is a chunk-level data error (400-class),
                // never an unhandled 500.
                throw new InvalidDataException($"Chunk '{chunkId}' contains malformed JSON: {ex.Message}");
            }

            using (doc)
            {
                var root = doc.RootElement;

                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("bomFormat", out var bomFormat) ||
                    bomFormat.ValueKind != JsonValueKind.String ||
                    !string.Equals(bomFormat.GetString(), "CycloneDX", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"Chunk '{chunkId}' is not a valid CycloneDX document (bomFormat must be \"CycloneDX\").");
                }

                if (specVersion is null &&
                    root.TryGetProperty("specVersion", out var sv) &&
                    sv.ValueKind == JsonValueKind.String)
                {
                    specVersion = sv.GetString();
                }

                if (root.TryGetProperty("components", out var componentsElement) &&
                    componentsElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var component in componentsElement.EnumerateArray())
                    {
                        if (component.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        var key = GetComponentKey(component);
                        if (key is not null)
                        {
                            // First-wins per sorted chunk order => deterministic.
                            components.TryAdd(key, component.Clone());
                        }
                    }
                }
            }
            // `json` and `doc` go out of scope here: only ONE chunk's inflated
            // JSON is alive at any moment.
        }

        using var output = new MemoryStream();
        long uncompressedBytes;
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            uncompressedBytes = WriteMergedDocument(gzip, components, specVersion, options);
        }

        return new MergeResult(output.ToArray(), uncompressedBytes, components.Count);
    }

    /// <summary>
    /// Deterministic deduplication key: purl when present, else bom-ref, else
    /// (type, group, name, version) joined with '|'. Null when the component
    /// carries no identifying data at all (defensive skip). All property reads
    /// are ValueKind-guarded so non-string type/name fields can never throw
    /// InvalidOperationException (GetString on a non-string token).
    /// </summary>
    internal static string? GetComponentKey(JsonElement component)
    {
        if (TryGetString(component, "purl") is { } purlValue && !string.IsNullOrWhiteSpace(purlValue))
        {
            return "purl:" + purlValue;
        }

        if (TryGetString(component, "bom-ref") is { } bomRefValue && !string.IsNullOrWhiteSpace(bomRefValue))
        {
            return "ref:" + bomRefValue;
        }

        var type = TryGetString(component, "type") ?? string.Empty;
        var group = TryGetString(component, "group") ?? string.Empty;
        var name = TryGetString(component, "name") ?? string.Empty;
        var version = TryGetString(component, "version") ?? string.Empty;

        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        return string.Join('|', type, group, name, version);
    }

    /// <summary>
    /// String property reader that NEVER throws on non-string tokens (returns
    /// null instead), keeping malformed component fields out of the 500 path.
    /// </summary>
    private static string? TryGetString(JsonElement element, string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var value) || value.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return value.GetString();
    }

    /// <summary>
    /// Streams the merged CycloneDX document straight into the supplied stream
    /// via Utf8JsonWriter (no intermediate DOM or full-document buffer); returns
    /// the uncompressed byte count written.
    /// </summary>
    private static long WriteMergedDocument(
        Stream target,
        SortedDictionary<string, JsonElement> components,
        string? specVersion,
        MergeOptions options)
    {
        var timestamp = options.Timestamp.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
        var writerOptions = new JsonWriterOptions { Indented = false, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var bytesWritten = 0L;

        using var tracking = new CountingStream(target, count => bytesWritten = count);
        using (var writer = new Utf8JsonWriter(tracking, writerOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("bomFormat", "CycloneDX");
            writer.WriteString("specVersion", specVersion ?? "1.6");
            writer.WriteNumber("version", 1);

            writer.WriteStartObject("metadata");
            writer.WriteString("timestamp", timestamp);

            writer.WriteStartArray("tools");
            writer.WriteStartObject();
            writer.WriteString("vendor", "anchore");
            writer.WriteString("name", "syft");
            if (string.IsNullOrWhiteSpace(options.SyftVersion))
            {
                writer.WriteNull("version");
            }
            else
            {
                writer.WriteString("version", options.SyftVersion);
            }
            writer.WriteEndObject();
            writer.WriteEndArray();

            writer.WriteStartArray("properties");
            WriteProperty(writer, "homelab:sbomRunId", options.RunId.ToString("D"));
            WriteProperty(writer, "homelab:chunksCompleted", options.ChunksCompleted.ToString());
            WriteProperty(writer, "homelab:chunksTotal", options.ChunksTotal.ToString());
            WriteProperty(writer, "homelab:overallStatus", options.OverallStatus);
            writer.WriteEndArray();

            writer.WriteEndObject(); // metadata

            writer.WriteStartArray("components");
            foreach (var (_, element) in components)
            {
                element.WriteTo(writer);
            }
            writer.WriteEndArray();

            writer.WriteEndObject();
        }

        return bytesWritten;
    }

    private static void WriteProperty(Utf8JsonWriter writer, string name, string value)
    {
        writer.WriteStartObject();
        writer.WriteString("name", name);
        writer.WriteString("value", value);
        writer.WriteEndObject();
    }

    /// <summary>
    /// Inflates one chunk payload under a hard cap (gzip-bomb guard). Throws
    /// InvalidDataException on missing gzip framing or cap overflow.
    /// </summary>
    internal static byte[] DecompressWithCap(byte[] gzip, long maxUncompressedBytes, string chunkId)
    {
        if (gzip.Length < 2 || gzip[0] != 0x1f || gzip[1] != 0x8b)
        {
            throw new InvalidDataException($"Chunk '{chunkId}' payload is not gzip-compressed.");
        }

        using var input = new GZipStream(new MemoryStream(gzip, writable: false), CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        long total = 0;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
            if (total > maxUncompressedBytes)
            {
                throw new InvalidDataException(
                    $"Chunk '{chunkId}' inflates beyond {maxUncompressedBytes} bytes (gzip bomb protection).");
            }

            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    /// <summary>In-memory source adapter so <see cref="Merge"/> shares the streamed path.</summary>
    private sealed class ListMergeChunkSource : MergeChunkSource
    {
        public ListMergeChunkSource(IReadOnlyList<MergeChunk> chunks)
            : base((chunkId, _) =>
            {
                var chunk = chunks.FirstOrDefault(c => string.Equals(c.ChunkId, chunkId, StringComparison.Ordinal));
                return Task.FromResult(chunk?.ContentGzip ?? Array.Empty<byte>());
            }, chunks.Select(c => c.ChunkId).ToList())
        {
        }
    }

    /// <summary>Stream decorator counting bytes written (for the uncompressed size).</summary>
    private sealed class CountingStream : Stream
    {
        private readonly Stream _inner;
        private readonly Action<long> _onCount;
        private long _count;

        public CountingStream(Stream inner, Action<long> onCount)
        {
            _inner = inner;
            _onCount = onCount;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Write(byte[] buffer, int offset, int count)
        {
            _inner.Write(buffer, offset, count);
            _count += count;
            _onCount(_count);
        }

        public override void Flush() => _inner.Flush();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _onCount(_count);
            }

            base.Dispose(disposing);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            _inner.Write(buffer, offset, count);
            _count += count;
            _onCount(_count);
            return Task.CompletedTask;
        }
    }
}