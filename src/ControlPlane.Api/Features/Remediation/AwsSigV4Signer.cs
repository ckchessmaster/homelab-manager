using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ControlPlane.Api.Features.Remediation;

/// <summary>
/// Minimal, dependency-free AWS Signature V4 request signer for the
/// SeaweedFS S3-compatible gateway (PUT/GET/HEAD only). Deliberately narrow:
/// it signs a single request with a precomputed payload SHA-256 (the caller
/// streams the body and hashes it on the fly), path-style addressing, and no
/// chunked/streaming encoding — enough for SeaweedFS and nothing more, so the
/// feature adds zero heavy S3 SDK surface to the API pods.
/// </summary>
public static class AwsSigV4Signer
{
    public const string Algorithm = "AWS4-HMAC-SHA256";

    /// <summary>
    /// Signs <paramref name="request"/> in place. <paramref name="payloadHash"/>
    /// is the hex SHA-256 of the request body (or the well-known empty-body /
    /// unsignedpayload constants). The caller MUST have set the Host header
    /// correctly (HttpClient does) and any x-amz-* headers it wants signed.
    /// </summary>
    public static void Sign(
        HttpRequestMessage request,
        string accessKey,
        string secretKey,
        string region,
        string service,
        string payloadHash,
        DateTimeOffset timestamp)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrEmpty(accessKey) || string.IsNullOrEmpty(secretKey))
        {
            throw new ArgumentException("S3 access key and secret key are required for SigV4 signing.");
        }

        var amzDate = timestamp.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var dateStamp = timestamp.ToUniversalTime().ToString("yyyyMMdd", CultureInfo.InvariantCulture);

        request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadHash);

        var uri = request.RequestUri ?? throw new InvalidOperationException("Request URI is required.");
        var host = uri.IdnHost;
        if (!uri.IsDefaultPort)
        {
            host = $"{uri.IdnHost}:{uri.Port}";
        }

        // Collect the headers to sign: host + x-amz-*, sorted ordinally.
        var headersToSign = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["host"] = host.ToLowerInvariant(),
        };
        foreach (var header in request.Headers)
        {
            if (header.Key.StartsWith("x-amz-", StringComparison.OrdinalIgnoreCase))
            {
                headersToSign[header.Key.ToLowerInvariant()] = string.Join(",", header.Value).Trim();
            }
        }

        var canonicalHeaders = new StringBuilder();
        var signedHeaders = new StringBuilder();
        foreach (var (name, value) in headersToSign)
        {
            canonicalHeaders.Append(name).Append(':').Append(value).Append('\n');
            if (signedHeaders.Length > 0)
            {
                signedHeaders.Append(';');
            }

            signedHeaders.Append(name);
        }

        var canonicalRequest = string.Join(
            "\n",
            request.Method.Method.ToUpperInvariant(),
            CanonicalUri(uri),
            CanonicalQueryString(uri),
            canonicalHeaders.ToString(),
            signedHeaders.ToString(),
            payloadHash);

        var credentialScope = $"{dateStamp}/{region}/{service}/aws4_request";
        var stringToSign = string.Join(
            "\n",
            Algorithm,
            amzDate,
            credentialScope,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalRequest))).ToLowerInvariant());

        var signingKey = DeriveSigningKey(secretKey, dateStamp, region, service);
        var signature = Convert.ToHexString(
            HMACSHA256.HashData(signingKey, Encoding.UTF8.GetBytes(stringToSign))).ToLowerInvariant();

        var authorization =
            $"{Algorithm} Credential={accessKey}/{credentialScope}, " +
            $"SignedHeaders={signedHeaders}, Signature={signature}";

        // Replace any pre-set Authorization header.
        request.Headers.Remove("Authorization");
        request.Headers.TryAddWithoutValidation("Authorization", authorization);
    }

    private static byte[] DeriveSigningKey(string secretKey, string dateStamp, string region, string service)
    {
        var kDate = HmacSha256(("AWS4" + secretKey)!, dateStamp);
        var kRegion = HmacSha256(kDate, region);
        var kService = HmacSha256(kRegion, service);
        return HmacSha256(kService, "aws4_request");
    }

    private static byte[] HmacSha256(string key, string data) =>
        HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(data));

    private static byte[] HmacSha256(byte[] key, string data) =>
        HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));

    /// <summary>
    /// URI-encodes each path segment (S3 'strict' encoding: unreserved = A-Z a-z
    /// 0-9 - _ . ~), preserving '/' separators.
    /// </summary>
    private static string CanonicalUri(Uri uri)
    {
        var path = uri.AbsolutePath;
        if (string.IsNullOrEmpty(path) || path == "/")
        {
            return "/";
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return "/" + string.Join("/", segments.Select(S3Encode));
    }

    private static string CanonicalQueryString(Uri uri)
    {
        var query = uri.Query;
        if (string.IsNullOrEmpty(query) || query == "?")
        {
            return string.Empty;
        }

        var parts = query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair =>
            {
                var idx = pair.IndexOf('=');
                var name = idx >= 0 ? pair[..idx] : pair;
                var value = idx >= 0 ? pair[(idx + 1)..] : string.Empty;
                return $"{S3Encode(name)}={S3Encode(value)}";
            })
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToList();

        return parts.Count > 0 ? string.Join("&", parts) : string.Empty;
    }

    private static string S3Encode(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')
                || c == '-' || c == '_' || c == '.' || c == '~')
            {
                sb.Append(c);
            }
            else
            {
                foreach (var b in Encoding.UTF8.GetBytes(c.ToString()))
                {
                    sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
                }
            }
        }

        return sb.ToString();
    }
}