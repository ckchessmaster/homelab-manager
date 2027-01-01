using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Options = Microsoft.Extensions.Options.Options;

namespace ControlPlane.Api.Features.Remediation;

/// <summary>
/// Local disk archive backend (RWX PVC fallback): writes
/// {LocalPath}/{key} using a UNIQUE temp path per replica plus an atomic
/// File.Move(..., overwrite: true), so concurrent pods sharing the PVC never
/// observe a half-written artifact. Keys are strictly validated (GUID segments
/// + fixed stream filenames) — no path traversal is possible.
/// </summary>
public class FileSystemScriptLogArchiveStore : IScriptLogArchiveStore
{
    public const string ProviderNameConstant = "Local";

    private readonly RemediationOptions _options;
    private readonly ILogger<FileSystemScriptLogArchiveStore> _logger;
    private readonly string _rootPath;

    public FileSystemScriptLogArchiveStore(
        IOptions<RemediationOptions> options,
        ILogger<FileSystemScriptLogArchiveStore> logger)
    {
        _options = options.Value;
        _logger = logger;

        _rootPath = ResolveRootPath(_options.LocalPath);
    }

    public string ProviderName => ProviderNameConstant;

    /// <summary>
    /// Resolves the archive root: the configured LocalPath when writable, else
    /// a per-process temp fallback (local dev / tests without a PVC).
    /// </summary>
    internal static string ResolveRootPath(string configuredPath)
    {
        try
        {
            Directory.CreateDirectory(configuredPath);
            var probe = Path.Combine(configuredPath, $".write-probe-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "probe");
            File.Delete(probe);
            return Path.GetFullPath(configuredPath);
        }
        catch (Exception)
        {
            var fallback = Path.Combine(Path.GetTempPath(), "controlplane-script-logs");
            Directory.CreateDirectory(fallback);
            return Path.GetFullPath(fallback);
        }
    }

    public async Task<ArchivedLogArtifact> PutAsync(
        string key,
        Stream content,
        long contentLength,
        string sha256Hex,
        CancellationToken cancellationToken = default)
    {
        if (!ScriptLogArchiveKeys.IsValid(key))
        {
            throw new ArgumentException("Invalid archive key.", nameof(key));
        }

        var maxBytes = Math.Max(1024, _options.MaxLogUploadBytes);
        if (contentLength > maxBytes)
        {
            throw new InvalidDataException($"Log artifact exceeds the {maxBytes} byte compressed cap.");
        }

        var fullPath = ResolveFullPath(key);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);

        // Unique temp path (RWX PVC safe across replicas) + atomic rename.
        var tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var target = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
            {
                var buffer = new byte[128 * 1024];
                long written = 0;
                int read;
                while ((read = await content.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
                {
                    written += read;
                    if (written > maxBytes)
                    {
                        throw new InvalidDataException($"Log artifact exceeds the {maxBytes} byte compressed cap.");
                    }

                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            try
            {
                File.Delete(tempPath);
            }
            catch
            {
                // Best-effort temp cleanup.
            }

            throw;
        }

        _logger.LogDebug("Archived remediation log artifact {Key} ({Bytes} bytes, local disk).", key, contentLength);
        return new ArchivedLogArtifact(key, contentLength, sha256Hex);
    }

    public Task<Stream?> OpenAsync(string key, CancellationToken cancellationToken = default)
    {
        if (!ScriptLogArchiveKeys.IsValid(key))
        {
            throw new ArgumentException("Invalid archive key.", nameof(key));
        }

        var fullPath = ResolveFullPath(key);
        if (!File.Exists(fullPath))
        {
            return Task.FromResult<Stream?>(null);
        }

        Stream stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
        return Task.FromResult<Stream?>(stream);
    }

    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        if (!ScriptLogArchiveKeys.IsValid(key))
        {
            return Task.FromResult(false);
        }

        return Task.FromResult(File.Exists(ResolveFullPath(key)));
    }

    private string ResolveFullPath(string key)
    {
        var fullPath = Path.GetFullPath(Path.Combine(_rootPath, key.Replace('/', Path.DirectorySeparatorChar)));
        if (!fullPath.StartsWith(_rootPath + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new ArgumentException("Archive key escapes the archive root.", nameof(key));
        }

        return fullPath;
    }
}

/// <summary>
/// SeaweedFS S3-compatible gateway backend: signs PUT/GET/HEAD with minimal
/// pure-.NET AWS Signature V4 (AwsSigV4Signer) over the named 'RemediationS3'
/// HttpClient (configured with DangerousAcceptAnyServerCertificateValidator to
/// accommodate homelab self-signed certificates, matching repo adapter
/// conventions).
///
/// Memory profile: the gzipped artifact is spooled to a disk temp file while
/// its COMPRESSED SHA-256 is computed (128 KiB buffers — never whole logs in
/// pod RAM), then the PUT is signed with the real payload hash (SeaweedFS,
/// unlike MinIO, does not reliably accept UNSIGNED-PAYLOAD) and streamed from
/// the temp file with an exact Content-Length. The caller-supplied
/// <paramref name="sha256Hex"/> covers the UNCOMPRESSED log and is persisted
/// on ScriptRunHost for archive verification. Credentials come from
/// configuration (Kubernetes Secret / env) and are never logged or returned.
/// </summary>
public class SeaweedFsS3LogArchiveStore : IScriptLogArchiveStore
{
    public const string ProviderNameConstant = "S3";
    public const string HttpClientName = "RemediationS3";
    private const string ServiceName = "s3";

    private readonly RemediationOptions _options;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<SeaweedFsS3LogArchiveStore> _logger;

    public SeaweedFsS3LogArchiveStore(
        IOptions<RemediationOptions> options,
        IHttpClientFactory httpClientFactory,
        ILogger<SeaweedFsS3LogArchiveStore> logger)
    {
        _options = options.Value;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public string ProviderName => ProviderNameConstant;

    public async Task<ArchivedLogArtifact> PutAsync(
        string key,
        Stream content,
        long contentLength,
        string sha256Hex,
        CancellationToken cancellationToken = default)
    {
        if (!ScriptLogArchiveKeys.IsValid(key))
        {
            throw new ArgumentException("Invalid archive key.", nameof(key));
        }

        var maxBytes = Math.Max(1024, _options.MaxLogUploadBytes);
        if (contentLength > maxBytes)
        {
            throw new InvalidDataException($"Log artifact exceeds the {maxBytes} byte compressed cap.");
        }

        // Spool to a disk temp file while hashing the compressed bytes (bounded
        // RAM), so the PUT can carry the real x-amz-content-sha256 + Content-Length.
        var tempPath = Path.Combine(Path.GetTempPath(), $"cp-remediation-s3-{Guid.NewGuid():N}.gz");
        string compressedSha256 = string.Empty;
        long spooledBytes = 0;
        try
        {
            (compressedSha256, spooledBytes) = await SpoolAndHashAsync(content, tempPath, maxBytes, cancellationToken);

            var request = new HttpRequestMessage(HttpMethod.Put, BuildUri(key));
            request.Content = new FileStreamContent(tempPath);
            request.Content.Headers.ContentLength = spooledBytes;

            AwsSigV4Signer.Sign(
                request,
                _options.S3AccessKey ?? string.Empty,
                _options.S3SecretKey ?? string.Empty,
                _options.S3Region,
                ServiceName,
                compressedSha256,
                DateTimeOffset.UtcNow);

            var client = _httpClientFactory.CreateClient(HttpClientName);
            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                throw new HttpRequestException(
                    $"SeaweedFS S3 PUT failed with HTTP {(int)response.StatusCode}: {Truncate(body)}");
            }
        }
        finally
        {
            try
            {
                File.Delete(tempPath);
            }
            catch
            {
                // Best-effort temp cleanup.
            }
        }

        _logger.LogDebug("Archived remediation log artifact {Key} ({Bytes} bytes, SeaweedFS S3).", key, spooledBytes);
        return new ArchivedLogArtifact(key, spooledBytes, sha256Hex);
    }

    public async Task<Stream?> OpenAsync(string key, CancellationToken cancellationToken = default)
    {
        if (!ScriptLogArchiveKeys.IsValid(key))
        {
            throw new ArgumentException("Invalid archive key.", nameof(key));
        }

        var request = new HttpRequestMessage(HttpMethod.Get, BuildUri(key));
        AwsSigV4Signer.Sign(
            request,
            _options.S3AccessKey ?? string.Empty,
            _options.S3SecretKey ?? string.Empty,
            _options.S3Region,
            ServiceName,
            EmptyBodySha256,
            DateTimeOffset.UtcNow);

        var client = _httpClientFactory.CreateClient(HttpClientName);
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            response.Dispose();
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            response.Dispose();
            throw new HttpRequestException($"SeaweedFS S3 GET failed with HTTP {(int)response.StatusCode}.");
        }

        // The caller owns the stream; disposing it also disposes the response.
        return response.Content.ReadAsStream(cancellationToken);
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
    {
        if (!ScriptLogArchiveKeys.IsValid(key))
        {
            return false;
        }

        var request = new HttpRequestMessage(HttpMethod.Head, BuildUri(key));
        AwsSigV4Signer.Sign(
            request,
            _options.S3AccessKey ?? string.Empty,
            _options.S3SecretKey ?? string.Empty,
            _options.S3Region,
            ServiceName,
            EmptyBodySha256,
            DateTimeOffset.UtcNow);

        var client = _httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, cancellationToken);
        return response.IsSuccessStatusCode;
    }

    /// <summary>
    /// SHA-256 of the empty body — the SigV4 payload hash for GET/HEAD requests.
    /// </summary>
    internal const string EmptyBodySha256 =
        "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    private static async Task<(string Sha256, long Bytes)> SpoolAndHashAsync(
        Stream source,
        string tempPath,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        using var hasher = System.Security.Cryptography.SHA256.Create();
        await using var target = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true);

        var buffer = new byte[128 * 1024];
        long written = 0;
        int read;
        while ((read = await source.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
        {
            written += read;
            if (written > maxBytes)
            {
                throw new InvalidDataException($"Log artifact exceeds the {maxBytes} byte compressed cap.");
            }

            hasher.TransformBlock(buffer, 0, read, null, 0);
            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        hasher.TransformFinalBlock(System.Array.Empty<byte>(), 0, 0);
        var hash = Convert.ToHexString(hasher.Hash!).ToLowerInvariant();
        return (hash, written);
    }

    private Uri BuildUri(string key)
    {
        var endpoint = (_options.S3Endpoint ?? string.Empty).TrimEnd('/');
        if (string.IsNullOrEmpty(endpoint))
        {
            throw new InvalidOperationException("RemediationLogs:S3Endpoint is not configured.");
        }

        // Path-style addressing (SeaweedFS default): {endpoint}/{bucket}/{key}.
        var encodedKey = string.Join("/", key.Split('/').Select(Uri.EscapeDataString));
        return new Uri($"{endpoint}/{Uri.EscapeDataString(_options.S3Bucket)}/{encodedKey}");
    }

    private static string Truncate(string value) =>
        string.IsNullOrEmpty(value) ? string.Empty : value.Length <= 256 ? value : value[..256];

    /// <summary>FileStream-backed HttpContent that disposes its file on dispose.</summary>
    private sealed class FileStreamContent : HttpContent
    {
        private readonly string _path;

        public FileStreamContent(string path)
        {
            _path = path;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            await using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
            await file.CopyToAsync(stream);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = new FileInfo(_path).Length;
            return true;
        }
    }
}

/// <summary>
/// Selects the archive backend from <see cref="RemediationOptions.Provider"/>:
/// 'S3' forces the SeaweedFS gateway (throws when unconfigured), 'Local' forces
/// the disk PVC, 'Auto' (default) picks S3 when S3Endpoint + credentials are
/// present, else Local.
/// </summary>
public static class ScriptLogArchiveStoreFactory
{
    public static IScriptLogArchiveStore Create(
        RemediationOptions options,
        IHttpClientFactory httpClientFactory,
        ILogger<FileSystemScriptLogArchiveStore> localLogger,
        ILogger<SeaweedFsS3LogArchiveStore> s3Logger)
    {
        var provider = (options.Provider ?? "Auto").Trim();

        var s3Configured = !string.IsNullOrWhiteSpace(options.S3Endpoint)
                           && !string.IsNullOrWhiteSpace(options.S3AccessKey)
                           && !string.IsNullOrWhiteSpace(options.S3SecretKey);

        if (string.Equals(provider, "S3", StringComparison.OrdinalIgnoreCase))
        {
            if (!s3Configured)
            {
                throw new InvalidOperationException(
                    "RemediationLogs:Provider=S3 requires S3Endpoint, S3AccessKey and S3SecretKey to be configured.");
            }

            return new SeaweedFsS3LogArchiveStore(
                Options.Create(options), httpClientFactory, s3Logger);
        }

        if (string.Equals(provider, "Local", StringComparison.OrdinalIgnoreCase))
        {
            return new FileSystemScriptLogArchiveStore(Options.Create(options), localLogger);
        }

        // Auto: S3 when fully configured, else the local disk fallback.
        if (s3Configured)
        {
            return new SeaweedFsS3LogArchiveStore(Options.Create(options), httpClientFactory, s3Logger);
        }

        return new FileSystemScriptLogArchiveStore(Options.Create(options), localLogger);
    }
}