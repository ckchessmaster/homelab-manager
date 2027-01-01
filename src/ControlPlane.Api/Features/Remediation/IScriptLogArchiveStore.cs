namespace ControlPlane.Api.Features.Remediation;

/// <summary>
/// Result of archiving one gzipped full-log artifact.
/// </summary>
/// <param name="Key">Store-relative object key (also the database archive key).</param>
/// <param name="Bytes">Compressed (gzipped) byte count.</param>
/// <param name="Sha256">Lowercase hex SHA-256 of the UNCOMPRESSED log content.</param>
public sealed record ArchivedLogArtifact(string Key, long Bytes, string Sha256);

/// <summary>
/// Builds and validates full-log archive keys: '{runId}/{hostId}/{stream}.log.gz'.
/// Every segment is strictly validated (GUIDs or the fixed stream filenames) so
/// a hand-edited database row can never produce a path-traversal key.
/// </summary>
public static class ScriptLogArchiveKeys
{
    public static string Build(Guid runId, Guid hostId, string stream)
    {
        if (stream != "stdout" && stream != "stderr")
        {
            throw new ArgumentException($"Stream must be 'stdout' or 'stderr'.", nameof(stream));
        }

        return $"{runId:D}/{hostId:D}/{stream}.log.gz";
    }

    /// <summary>
    /// Validates a store key: three '/'-separated segments — run GUID, host
    /// GUID, and 'stdout.log.gz' | 'stderr.log.gz'. Returns false on any
    /// deviation (including '..' or absolute paths).
    /// </summary>
    public static bool IsValid(string? key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        var segments = key.Split('/');
        if (segments.Length != 3)
        {
            return false;
        }

        if (!Guid.TryParseExact(segments[0], "D", out _) || !Guid.TryParseExact(segments[1], "D", out _))
        {
            return false;
        }

        return segments[2] == "stdout.log.gz" || segments[2] == "stderr.log.gz";
    }
}

/// <summary>
/// Pluggable full-log archive backend for remediation script runs:
/// SeaweedFS S3-compatible gateway (SigV4) or local disk PVC fallback.
/// Implementations stream (never buffer whole multi-MiB logs in pod RAM).
/// </summary>
public interface IScriptLogArchiveStore
{
    /// <summary>'S3' or 'Local' — persisted on ScriptRunHost.LogArchiveProvider.</summary>
    string ProviderName { get; }

    /// <summary>
    /// Streams <paramref name="content"/> to the archive under <paramref name="key"/>,
    /// enforcing the compressed size cap. <paramref name="contentLength"/> and
    /// <paramref name="sha256Hex"/> (of the UNCOMPRESSED log) are computed by the
    /// caller while streaming from the agent.
    /// </summary>
    Task<ArchivedLogArtifact> PutAsync(
        string key,
        Stream content,
        long contentLength,
        string sha256Hex,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens the archived artifact for reading (full-log download / preview
    /// backfill). Null when the key does not exist.
    /// </summary>
    Task<Stream?> OpenAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>True when the artifact exists.</summary>
    Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default);
}