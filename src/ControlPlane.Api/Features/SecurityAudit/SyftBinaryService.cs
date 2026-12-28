using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace ControlPlane.Api.Features.SecurityAudit;

/// <summary>
/// Result of resolving (cached or freshly downloaded + verified) a syft binary.
/// </summary>
/// <param name="FilePath">Absolute path to the executable on this pod.</param>
/// <param name="Version">Pinned syft semantic version (no leading 'v').</param>
/// <param name="Arch">Canonical architecture key (e.g. 'linux-amd64').</param>
/// <param name="Sha256">Lowercase hex SHA-256 of the executable file itself.</param>
/// <param name="FileName">Suggested download file name (e.g. 'syft-linux-amd64').</param>
/// <param name="SizeBytes">Executable size in bytes.</param>
public record SyftBinaryInfo(
    string FilePath,
    string Version,
    string Arch,
    string Sha256,
    string FileName,
    long SizeBytes);

public interface ISyftBinaryService
{
    /// <summary>
    /// Returns the cached syft binary for <paramref name="arch"/>, downloading,
    /// checksum-verifying, and extracting it from the pinned upstream release on a
    /// cold cache. Concurrent requests for the same architecture coalesce into a
    /// single upstream download. Throws <see cref="NotSupportedException"/> for
    /// unknown architectures/versions; <see cref="HttpRequestException"/> or
    /// <see cref="InvalidDataException"/> when the upstream artifact fails
    /// verification (callers map these to 502 with diagnostics).
    /// </summary>
    Task<SyftBinaryInfo> GetOrDownloadAsync(string arch, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns cached metadata without triggering a download (null when cold).
    /// </summary>
    SyftBinaryInfo? TryGetCachedMetadata(string arch);
}

/// <summary>
/// Downloads, SHA-256-verifies, caches, and serves the pinned anchore/syft
/// companion binary so managed compute nodes never need direct internet egress:
/// the Go agent fetches the raw executable from
/// GET /api/v1/agents/tools/syft/{arch} (outbound HTTPS only).
///
/// Supply-chain posture mirrors the trivy pin in the API Dockerfile: a strict
/// SemVer version, the official syft_{version}_checksums.txt manifest, constant-time
/// checksum comparison, and atomic file replacement.
/// </summary>
public partial class SyftBinaryService : ISyftBinaryService
{
    public const string HttpClientName = "SyftBinaryServiceClient";

    private static readonly Regex SemVerPattern = MyRegex();

    [GeneratedRegex(@"^\d+\.\d+\.\d+$")]
    private static partial Regex MyRegex();

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IOptions<SecurityAuditOptions> _options;
    private readonly ILogger<SyftBinaryService> _logger;

    /// <summary>Per-architecture download coalescing (one upstream fetch per pod).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    private readonly Lazy<string> _cacheDir;

    public SyftBinaryService(
        IHttpClientFactory httpClientFactory,
        IOptions<SecurityAuditOptions> options,
        ILogger<SyftBinaryService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _options = options;
        _logger = logger;
        _cacheDir = new Lazy<string>(ResolveCacheDir);
    }

    private sealed record ArchSpec(string CanonicalKey, string OsPart, string ArchPart, string ArchiveName, string BinaryEntry, string CacheFileName, bool IsZip);

    private static readonly Dictionary<string, ArchSpec> SupportedArchitectures = new(StringComparer.OrdinalIgnoreCase)
    {
        ["linux-amd64"] = new("linux-amd64", "linux", "amd64", "syft_{V}_linux_amd64.tar.gz", "syft", "syft-{V}-linux-amd64", false),
        ["linux-arm64"] = new("linux-arm64", "linux", "arm64", "syft_{V}_linux_arm64.tar.gz", "syft", "syft-{V}-linux-arm64", false),
        ["windows-amd64"] = new("windows-amd64", "windows", "amd64", "syft_{V}_windows_amd64.zip", "syft.exe", "syft-{V}-windows-amd64.exe", true),
    };

    private static readonly Dictionary<string, string> ArchAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["amd64"] = "linux-amd64",
        ["x86_64"] = "linux-amd64",
        ["x64"] = "linux-amd64",
        ["arm64"] = "linux-arm64",
        ["aarch64"] = "linux-arm64",
        ["windows-x64"] = "windows-amd64",
        ["win-x64"] = "windows-amd64",
        ["windows"] = "windows-amd64",
        ["win"] = "windows-amd64",
    };

    /// <summary>
    /// Normalizes a user/agent-supplied architecture string to a canonical key
    /// ('linux-amd64', 'linux-arm64', 'windows-amd64'). Returns null when unsupported.
    /// </summary>
    public static string? NormalizeArch(string? arch)
    {
        if (string.IsNullOrWhiteSpace(arch)) return null;
        var trimmed = arch.Trim().ToLowerInvariant();
        if (SupportedArchitectures.ContainsKey(trimmed)) return trimmed;
        return ArchAliases.TryGetValue(trimmed, out var canonical) ? canonical : null;
    }

    /// <summary>
    /// Validates a syft version string against strict SemVer (X.Y.Z) before it is
    /// interpolated into upstream URLs or cache file names (blocks path traversal
    /// and injection via SecurityAudit:SyftVersion configuration).
    /// </summary>
    public static bool IsValidVersion(string? version) =>
        !string.IsNullOrWhiteSpace(version) && SemVerPattern.IsMatch(version);

    private string Version => _options.Value.SyftVersion;

    private string ResolveCacheDir()
    {
        // Priority: SecurityAudit:SyftCacheDir config (or SecurityAudit__SyftCacheDir
        // env set by Helm) -> SYFT_CACHE_DIR env (set in the API Dockerfile) ->
        // process temp directory (standalone/dev runs on read-only or locked-down hosts).
        var candidates = new[]
        {
            _options.Value.SyftCacheDir,
            Environment.GetEnvironmentVariable("SYFT_CACHE_DIR"),
        };

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            try
            {
                Directory.CreateDirectory(candidate);
                return candidate;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Syft cache directory '{Dir}' is not usable; trying next candidate.", candidate);
            }
        }

        var fallback = Path.Combine(Path.GetTempPath(), "controlplane-syft-cache");
        Directory.CreateDirectory(fallback);
        return fallback;
    }

    private string CacheDir => _cacheDir.Value;

    private ArchSpec GetSpec(string arch)
    {
        var canonical = NormalizeArch(arch);
        if (canonical is null)
        {
            throw new NotSupportedException(
                $"Unsupported architecture '{arch}'. Supported: linux-amd64, linux-arm64, windows-amd64.");
        }

        if (!IsValidVersion(Version))
        {
            throw new NotSupportedException(
                $"Configured SecurityAudit:SyftVersion '{Version}' is not a strict semantic version (X.Y.Z).");
        }

        var spec = SupportedArchitectures[canonical];
        return spec with
        {
            ArchiveName = spec.ArchiveName.Replace("{V}", Version),
            CacheFileName = spec.CacheFileName.Replace("{V}", Version),
        };
    }

    public SyftBinaryInfo? TryGetCachedMetadata(string arch)
    {
        ArchSpec spec;
        try
        {
            spec = GetSpec(arch);
        }
        catch (NotSupportedException)
        {
            return null;
        }

        var binaryPath = Path.Combine(CacheDir, spec.CacheFileName);
        var hashPath = binaryPath + ".sha256";
        if (!File.Exists(binaryPath) || !File.Exists(hashPath)) return null;

        try
        {
            var info = new FileInfo(binaryPath);
            if (info.Length <= 0) return null;
            var sha = File.ReadAllText(hashPath).Trim();
            if (sha.Length != 64) return null;
            return new SyftBinaryInfo(binaryPath, Version, spec.CanonicalKey, sha.ToLowerInvariant(), spec.CacheFileName, info.Length);
        }
        catch (IOException)
        {
            return null;
        }
    }

    public async Task<SyftBinaryInfo> GetOrDownloadAsync(string arch, CancellationToken cancellationToken = default)
    {
        var spec = GetSpec(arch);

        var cached = TryGetCachedMetadata(spec.CanonicalKey);
        if (cached is not null) return cached;

        // Coalesce concurrent cold-cache requests (multiple hosts / replicas) into
        // a single upstream download per architecture.
        var gate = _locks.GetOrAdd(spec.CanonicalKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            cached = TryGetCachedMetadata(spec.CanonicalKey);
            if (cached is not null) return cached;

            return await DownloadAndVerifyAsync(spec, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<SyftBinaryInfo> DownloadAndVerifyAsync(ArchSpec spec, CancellationToken cancellationToken)
    {
        using var client = CreateClient();
        var baseUrl = _options.Value.SyftReleaseBaseUrl.TrimEnd('/');
        var archiveUrl = $"{baseUrl}/v{Version}/{spec.ArchiveName}";
        var checksumsUrl = $"{baseUrl}/v{Version}/syft_{Version}_checksums.txt";

        _logger.LogInformation("Downloading syft {Version} ({Arch}) from {Url}", Version, spec.CanonicalKey, archiveUrl);

        // 1. Fetch the official checksums manifest and extract the expected SHA-256
        //    for the exact archive filename (fail closed when absent).
        var checksumsText = await DownloadTextAsync(client, checksumsUrl, cancellationToken);
        if (!TryParseChecksum(checksumsText, spec.ArchiveName, out var expectedSha))
        {
            throw new InvalidDataException(
                $"Upstream checksums.txt for syft {Version} does not list '{spec.ArchiveName}'.");
        }

        // 2. Stream the archive to a temp file, computing its SHA-256 while writing.
        var tempDir = EnsureTempDir();
        var tempArchive = Path.Combine(tempDir, $"syft-{Version}-{spec.CanonicalKey}-{Guid.NewGuid():N}.{(spec.IsZip ? "zip" : "tar.gz")}");
        var tempBinary = tempArchive + ".bin";
        try
        {
            var actualSha = await DownloadFileAsync(client, archiveUrl, tempArchive, cancellationToken);
            if (!CryptographicOperations.FixedTimeEquals(
                    Encoding.ASCII.GetBytes(expectedSha),
                    Encoding.ASCII.GetBytes(actualSha)))
            {
                throw new InvalidDataException(
                    $"SHA-256 mismatch for {spec.ArchiveName}: expected {expectedSha}, got {actualSha}. Refusing to cache a corrupted/tampered archive.");
            }

            // 3. Extract only the syft executable (path-traversal safe: exact file-name match).
            if (spec.IsZip)
            {
                ExtractFromZip(tempArchive, spec.BinaryEntry, tempBinary);
            }
            else
            {
                await ExtractFromTarGzAsync(tempArchive, spec.BinaryEntry, tempBinary, cancellationToken);
            }

            // 4. Hash the extracted executable, install 0755 on Unix, and move atomically.
            var binarySha = await ComputeSha256Async(tempBinary, cancellationToken);

            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(tempBinary,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                        UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Could not set unix execute permissions on {Path}", tempBinary);
                }
            }

            var finalPath = Path.Combine(CacheDir, spec.CacheFileName);
            var stagingPath = finalPath + ".tmp";
            File.Move(tempBinary, stagingPath, overwrite: true);
            File.Move(stagingPath, finalPath, overwrite: true);
            File.WriteAllText(finalPath + ".sha256", binarySha);

            UpdateManifest(spec, binarySha);

            var size = new FileInfo(finalPath).Length;
            _logger.LogInformation("Cached syft {Version} ({Arch}) at {Path} ({Bytes} bytes)", Version, spec.CanonicalKey, finalPath, size);
            return new SyftBinaryInfo(finalPath, Version, spec.CanonicalKey, binarySha, spec.CacheFileName, size);
        }
        finally
        {
            TryDelete(tempArchive);
            TryDelete(tempBinary);
        }
    }

    private string EnsureTempDir()
    {
        try
        {
            Directory.CreateDirectory(CacheDir);
            return CacheDir;
        }
        catch (IOException)
        {
            return Path.GetTempPath();
        }
        catch (UnauthorizedAccessException)
        {
            return Path.GetTempPath();
        }
    }

    private void UpdateManifest(ArchSpec spec, string sha256)
    {
        try
        {
            var manifestPath = Path.Combine(CacheDir, "syft-manifest.json");
            Dictionary<string, object> manifest = new(StringComparer.Ordinal);
            if (File.Exists(manifestPath))
            {
                try
                {
                    manifest = JsonSerializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(manifestPath))
                               ?? new Dictionary<string, object>(StringComparer.Ordinal);
                }
                catch (JsonException)
                {
                    manifest = new Dictionary<string, object>(StringComparer.Ordinal);
                }
            }

            manifest[spec.CanonicalKey] = new
            {
                version = Version,
                arch = spec.CanonicalKey,
                fileName = spec.CacheFileName,
                sha256,
                sizeBytes = new FileInfo(Path.Combine(CacheDir, spec.CacheFileName)).Length,
                cachedAtUtc = DateTimeOffset.UtcNow,
            };

            File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            // Manifest is diagnostics-only; never fail the download over it.
            _logger.LogDebug(ex, "Could not update syft cache manifest.");
        }
    }

    private HttpClient CreateClient()
    {
        var client = _httpClientFactory.CreateClient(HttpClientName);
        client.Timeout = TimeSpan.FromSeconds(Math.Max(30, _options.Value.SyftDownloadTimeoutSeconds));
        if (!client.DefaultRequestHeaders.UserAgent.Any())
        {
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("ControlPlane-SyftCache", "1.0"));
        }

        return client;
    }

    private static async Task<string> DownloadTextAsync(HttpClient client, string url, CancellationToken ct)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseContentRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Upstream returned HTTP {(int)response.StatusCode} for {url}.");
        }

        return await response.Content.ReadAsStringAsync(ct);
    }

    private static async Task<string> DownloadFileAsync(HttpClient client, string url, string destPath, CancellationToken ct)
    {
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"Upstream returned HTTP {(int)response.StatusCode} for {url}.");
        }

        // Stream to disk while hashing in a single pass (no second file open,
        // no full-archive buffering in memory).
        using var hash = SHA256.Create();
        await using var source = await response.Content.ReadAsStreamAsync(ct);
        await using var target = File.Create(destPath);

        var buffer = new byte[81920];
        int read;
        while ((read = await source.ReadAsync(buffer, ct)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, read), ct);
            hash.TransformBlock(buffer, 0, read, null, 0);
        }

        hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(hash.Hash!).ToLowerInvariant();
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        using var hash = SHA256.Create();
        await using var stream = File.OpenRead(path);
        var digest = await hash.ComputeHashAsync(stream, ct);
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    /// <summary>
    /// Parses a syft-style checksums.txt (one '&lt;sha256&gt;  &lt;filename&gt;' line per
    /// artifact) and returns the digest for the exact archive filename.
    /// </summary>
    public static bool TryParseChecksum(string checksumsText, string archiveFileName, out string sha256)
    {
        sha256 = string.Empty;
        foreach (var rawLine in checksumsText.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;

            // sha256sum format: "<64-hex>  <filename>" (two spaces) or tab-separated.
            var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            if (!string.Equals(parts[1], archiveFileName, StringComparison.OrdinalIgnoreCase)) continue;
            if (parts[0].Length != 64 || !parts[0].All(Uri.IsHexDigit)) continue;

            sha256 = parts[0].ToLowerInvariant();
            return true;
        }

        return false;
    }

    /// <summary>
    /// Extracts the named regular file from a .tar.gz archive (path-traversal safe:
    /// only the exact base name matches).
    /// </summary>
    public static async Task ExtractFromTarGzAsync(string archivePath, string entryName, string destPath, CancellationToken ct = default)
    {
        await using var fileStream = File.OpenRead(archivePath);
        await using var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress);
        await using var tarReader = new TarReader(gzipStream, leaveOpen: true);

        TarEntry? entry;
        while ((entry = await tarReader.GetNextEntryAsync(cancellationToken: ct)) is not null)
        {
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)) continue;
            if (!string.Equals(Path.GetFileName(entry.Name), entryName, StringComparison.OrdinalIgnoreCase)) continue;

            if (File.Exists(destPath)) File.Delete(destPath);
            await entry.ExtractToFileAsync(destPath, overwrite: true, ct);
            return;
        }

        throw new InvalidDataException($"Archive '{Path.GetFileName(archivePath)}' does not contain '{entryName}'.");
    }

    /// <summary>
    /// Extracts the named entry from a .zip archive (path-traversal safe: only the
    /// exact base name matches, directories are ignored).
    /// </summary>
    public static void ExtractFromZip(string archivePath, string entryName, string destPath)
    {
        using var archive = ZipFile.OpenRead(archivePath);
        var entry = archive.Entries.FirstOrDefault(e =>
            string.Equals(Path.GetFileName(e.FullName), entryName, StringComparison.OrdinalIgnoreCase) &&
            e.Length > 0);

        if (entry is null)
        {
            throw new InvalidDataException($"Archive '{Path.GetFileName(archivePath)}' does not contain '{entryName}'.");
        }

        if (File.Exists(destPath)) File.Delete(destPath);
        entry.ExtractToFile(destPath, overwrite: true);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
    }
}