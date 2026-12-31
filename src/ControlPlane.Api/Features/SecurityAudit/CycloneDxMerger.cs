using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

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
/// </summary>
public static class CycloneDxMerger
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never,
        WriteIndented = false,
    };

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
    /// Merges the supplied chunk payloads (caller supplies them SORTED by ChunkId
    /// for determinism) into one CycloneDX document. Throws InvalidDataException
    /// when a chunk exceeds the inflated cap, is not gzip, or is not a valid
    /// CycloneDX document — the caller surfaces that as a chunk-level failure
    /// without corrupting the stored SBOM.
    /// </summary>
    public static MergeResult Merge(IReadOnlyList<MergeChunk> chunks, MergeOptions options)
    {
        var components = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        string? specVersion = null;
        long totalUncompressed = 0;

        foreach (var chunk in chunks)
        {
            var json = DecompressWithCap(chunk.ContentGzip, options.MaxUncompressedBytes, chunk.ChunkId);
            totalUncompressed += json.LongLength;
            if (totalUncompressed > options.MaxUncompressedBytes)
            {
                throw new InvalidDataException(
                    $"Merged SBOM inflates beyond {options.MaxUncompressedBytes} bytes (gzip bomb protection).");
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("bomFormat", out var bomFormat) ||
                bomFormat.ValueKind != JsonValueKind.String ||
                !string.Equals(bomFormat.GetString(), "CycloneDX", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Chunk '{chunk.ChunkId}' is not a valid CycloneDX document (bomFormat must be \"CycloneDX\").");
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

        var merged = BuildMergedDocument(components, specVersion, options);
        var mergedJson = JsonSerializer.SerializeToUtf8Bytes(merged, WriteOptions);

        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(mergedJson);
        }

        return new MergeResult(output.ToArray(), mergedJson.LongLength, components.Count);
    }

    /// <summary>
    /// Deterministic deduplication key: purl when present, else bom-ref, else
    /// (type, group, name, version) joined with '|'. Null when the component
    /// carries no identifying data at all (defensive skip).
    /// </summary>
    internal static string? GetComponentKey(JsonElement component)
    {
        if (component.TryGetProperty("purl", out var purl) && purl.ValueKind == JsonValueKind.String)
        {
            var purlValue = purl.GetString();
            if (!string.IsNullOrWhiteSpace(purlValue))
            {
                return "purl:" + purlValue;
            }
        }

        if (component.TryGetProperty("bom-ref", out var bomRef) && bomRef.ValueKind == JsonValueKind.String)
        {
            var bomRefValue = bomRef.GetString();
            if (!string.IsNullOrWhiteSpace(bomRefValue))
            {
                return "ref:" + bomRefValue;
            }
        }

        var type = component.TryGetProperty("type", out var t) ? t.GetString() ?? string.Empty : string.Empty;
        var group = component.TryGetProperty("group", out var g) && g.ValueKind == JsonValueKind.String ? g.GetString() ?? string.Empty : string.Empty;
        var name = component.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
        var version = component.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;

        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        return string.Join('|', type, group, name, version);
    }

    private static JsonObject BuildMergedDocument(
        SortedDictionary<string, JsonElement> components,
        string? specVersion,
        MergeOptions options)
    {
        var timestamp = options.Timestamp.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

        var document = new JsonObject
        {
            ["bomFormat"] = "CycloneDX",
            ["specVersion"] = specVersion ?? "1.6",
            ["version"] = 1,
        };

        var properties = new JsonArray
        {
            new JsonObject { ["name"] = "homelab:sbomRunId", ["value"] = options.RunId.ToString("D") },
            new JsonObject { ["name"] = "homelab:chunksCompleted", ["value"] = options.ChunksCompleted.ToString() },
            new JsonObject { ["name"] = "homelab:chunksTotal", ["value"] = options.ChunksTotal.ToString() },
            new JsonObject { ["name"] = "homelab:overallStatus", ["value"] = options.OverallStatus },
        };

        var tools = new JsonArray
        {
            new JsonObject
            {
                ["vendor"] = "anchore",
                ["name"] = "syft",
                ["version"] = string.IsNullOrWhiteSpace(options.SyftVersion) ? null : options.SyftVersion,
            }
        };

        document["metadata"] = new JsonObject
        {
            ["timestamp"] = timestamp,
            ["tools"] = tools,
            ["properties"] = properties,
        };

        var componentsArray = new JsonArray();
        foreach (var (_, element) in components)
        {
            componentsArray.Add(element);
        }

        document["components"] = componentsArray;
        return document;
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
}