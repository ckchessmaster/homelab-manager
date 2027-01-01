using System.Security.Cryptography;
using System.Text;

namespace ControlPlane.Api.Features.Remediation;

/// <summary>
/// Canonical script normalization + digest shared by staging, approval, and
/// dispatch. The Go agent (runner.NormalizeScriptContent / ComputeScriptSha256)
/// implements the IDENTICAL transformation — CRLF collapses to LF first, then
/// LF expands to CRLF for windows targets — and re-verifies the digest before
/// launch. Any drift between the two implementations fails the run closed
/// (SHA-256 mismatch), which is the intended safety property.
/// </summary>
public static class RemediationScriptNormalizer
{
    /// <summary>Maximum accepted script body size (256 KiB).</summary>
    public const int MaxScriptBodyBytes = 256 * 1024;

    public static string Normalize(string scriptBody, string osType)
    {
        ArgumentNullException.ThrowIfNull(scriptBody);

        var normalized = scriptBody.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (string.Equals(osType, "windows", StringComparison.OrdinalIgnoreCase))
        {
            normalized = normalized.Replace("\n", "\r\n", StringComparison.Ordinal);
        }

        return normalized;
    }

    /// <summary>Lowercase hex SHA-256 of the content's UTF-8 bytes.</summary>
    public static string ComputeSha256(string content)
    {
        ArgumentNullException.ThrowIfNull(content);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(content));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>Normalize + digest in one step (the staged <c>ScriptSha256</c>).</summary>
    public static (string Normalized, string Sha256) NormalizeAndHash(string scriptBody, string osType)
    {
        var normalized = Normalize(scriptBody, osType);
        return (normalized, ComputeSha256(normalized));
    }
}