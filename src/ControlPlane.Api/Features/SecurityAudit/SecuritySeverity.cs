namespace ControlPlane.Api.Features.SecurityAudit;

/// <summary>
/// Normalized severity ranks shared across the security audit engine.
/// </summary>
public static class SecuritySeverity
{
    public const string Critical = "Critical";
    public const string High = "High";
    public const string Medium = "Medium";
    public const string Low = "Low";
    public const string Unknown = "Unknown";

    private static readonly Dictionary<string, int> Ranks = new(StringComparer.OrdinalIgnoreCase)
    {
        [Critical] = 4,
        [High] = 3,
        [Medium] = 2,
        [Low] = 1,
        [Unknown] = 0
    };

    /// <summary>
    /// Sort rank (higher = more severe). Unknown sorts lowest.
    /// </summary>
    public static int Rank(string? severity) =>
        severity is not null && Ranks.TryGetValue(severity, out var r) ? r : 0;

    /// <summary>
    /// Normalizes an arbitrary severity string from any source (agent, OSV, Trivy, OPNsense,
    /// Artifact Hub) into one of Critical/High/Medium/Low/Unknown.
    /// </summary>
    public static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return Unknown;

        var value = raw.Trim();

        // Direct normalized matches.
        if (Ranks.ContainsKey(value))
        {
            return char.ToUpperInvariant(value[0]) + value[1..].ToLowerInvariant();
        }

        switch (value.ToLowerInvariant())
        {
            // Critical band
            case "critical":
            case "urgent":
            case "severe":
            case "9":
            case "10":
                return Critical;

            // High band
            case "high":
            case "important":
            case "moderately-high":
            case "7":
            case "8":
            case "8.9":
            case "9.0":
                return High;

            // Medium band
            case "medium":
            case "moderate":
            case "moderator":
            case "5":
            case "6":
            case "6.9":
                return Medium;

            // Low band
            case "low":
            case "minor":
            case "none":
            case "negligible":
            case "1":
            case "2":
            case "3":
            case "3.9":
                return Low;

            default:
                return Unknown;
        }
    }

    /// <summary>
    /// Maps a numeric CVSS base score (0.0-10.0) to a normalized severity band.
    /// </summary>
    public static string FromCvss(double? score)
    {
        if (score is null) return Unknown;
        return score.Value switch
        {
            >= 9.0 => Critical,
            >= 7.0 => High,
            >= 4.0 => Medium,
            > 0.0 => Low,
            _ => Unknown
        };
    }
}