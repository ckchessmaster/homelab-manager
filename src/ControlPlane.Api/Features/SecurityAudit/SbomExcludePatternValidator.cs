using System.Text.Json;

namespace ControlPlane.Api.Features.SecurityAudit;

/// <summary>
/// Shared normalization &amp; validation for operator-configured syft --exclude
/// patterns (global <see cref="SecurityAuditSettings.SbomExtraExcludes"/> and
/// per-host <c>AgentState.SbomExcludePatternsJson</c>).
///
/// Mirrors syft's directory-source resolver rules: patterns are resolved
/// RELATIVE TO THE SCAN ROOT and only accepted with a './', '*/', or '**/'
/// prefix. Absolute paths ('/proc/**'), drive letters ('C:\...'), and control
/// characters are rejected by syft with "invalid exclusion pattern(s)" and
/// abort the scan, so they are rejected here with a clear message instead.
/// Backslashes are converted to forward slashes because syft slash-normalizes
/// every indexed path on all platforms (matching the Go agent's
/// ValidateExcludePattern).
/// </summary>
public static class SbomExcludePatternValidator
{
    /// <summary>Maximum patterns per scope (global or per-host).</summary>
    public const int MaxPatternsPerScope = 50;

    /// <summary>
    /// Maximum merged (global + per-host) patterns forwarded to one agent
    /// 'collect_sbom' command; the dispatcher caps the merged list at this.
    /// </summary>
    public const int MaxMergedPatterns = 100;

    /// <summary>Maximum length of a single pattern.</summary>
    public const int MaxPatternLength = 256;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Normalizes and validates a list of patterns: trims entries, drops
    /// blanks, converts backslashes to forward slashes, and deduplicates
    /// preserving first-seen order. Returns the normalized patterns and the
    /// list of rejected (invalid) entries verbatim for the caller's error message.
    /// </summary>
    public static (IReadOnlyList<string> Normalized, IReadOnlyList<string> Invalid) Validate(
        IEnumerable<string>? patterns)
    {
        var normalized = new List<string>();
        var invalid = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var raw in patterns ?? Enumerable.Empty<string>())
        {
            var candidate = (raw ?? string.Empty).Trim().Replace('\\', '/');
            if (candidate.Length == 0)
            {
                continue; // blank lines are dropped silently
            }

            if (ValidateSingle(candidate) is string error)
            {
                invalid.Add(candidate);
                continue;
            }

            if (seen.Add(candidate))
            {
                normalized.Add(candidate);
            }
        }

        return (normalized, invalid);
    }

    /// <summary>
    /// Validates a single already-normalized pattern; returns an error message
    /// or null when valid.
    /// </summary>
    public static string? ValidateSingle(string pattern)
    {
        if (pattern.Length == 0)
        {
            return "exclude pattern is empty";
        }
        if (pattern.Length > MaxPatternLength)
        {
            return $"exclude pattern exceeds {MaxPatternLength} characters";
        }
        if (pattern.Contains(':'))
        {
            return "exclude pattern must not contain ':' (drive letters are not allowed; patterns are scan-root relative)";
        }
        if (pattern.Any(char.IsControl))
        {
            return "exclude pattern contains control characters";
        }
        if (!pattern.StartsWith("./", StringComparison.Ordinal) &&
            !pattern.StartsWith("*/", StringComparison.Ordinal) &&
            !pattern.StartsWith("**/", StringComparison.Ordinal))
        {
            return "exclude pattern must start with './', '*/', or '**/' (syft resolver validation)";
        }
        return null;
    }

    /// <summary>
    /// Validates + normalizes enforcing <see cref="MaxPatternsPerScope"/>.
    /// Throws <see cref="ArgumentException"/> listing the invalid patterns when
    /// any entry fails validation or the count cap is exceeded (endpoint callers
    /// map this to HTTP 400). <paramref name="scopeName"/> names the scope in
    /// the error message ("global SBOM extra excludes" / "host SBOM excludes").
    /// </summary>
    public static IReadOnlyList<string> ValidateOrThrow(IEnumerable<string>? patterns, string scopeName)
    {
        var (normalized, invalid) = Validate(patterns);
        if (invalid.Count > 0)
        {
            throw new ArgumentException(
                $"Invalid SBOM exclude pattern(s) in {scopeName}: {string.Join(", ", invalid)}. " +
                "Patterns must be scan-root relative globs starting with './', '*/', or '**/' (forward slashes; no drive letters).");
        }
        if (normalized.Count > MaxPatternsPerScope)
        {
            throw new ArgumentException(
                $"Too many SBOM exclude patterns in {scopeName}: {normalized.Count} (max {MaxPatternsPerScope}).");
        }
        return normalized;
    }

    /// <summary>
    /// Deserializes a persisted JSON array of patterns. Null/empty/invalid JSON
    /// yields an empty list (legacy rows predate the column; a corrupt value
    /// must never break dispatch).
    /// </summary>
    public static IReadOnlyList<string> DeserializePatterns(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<string>();
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json, JsonOptions) ?? new List<string>();
        }
        catch (JsonException)
        {
            return new List<string>();
        }
    }

    /// <summary>
    /// Serializes patterns to a JSON array string (null when empty, so the
    /// column stays nullable and "explicitly cleared" rows remain compact).
    /// </summary>
    public static string? SerializePatterns(IReadOnlyList<string>? patterns)
    {
        if (patterns is null || patterns.Count == 0)
        {
            return null;
        }

        return JsonSerializer.Serialize(patterns, JsonOptions);
    }
}