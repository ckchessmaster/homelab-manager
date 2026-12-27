using ControlPlane.Api.Storage.Entities;

namespace ControlPlane.Api.Features.SecurityAudit;

/// <summary>
/// Pure suppression-rule matching logic shared by the scan pipeline and the
/// rule CRUD endpoints. Match precedence (most specific first):
/// fingerprint &gt; cve &gt; advisory &gt; package. Within one match type, an
/// asset-scoped rule wins over a fleet-wide rule.
/// </summary>
public static class SuppressionRuleEvaluator
{
    public static readonly string[] MatchTypePrecedence = { "fingerprint", "cve", "advisory", "package" };

    public static bool IsRuleActive(SecuritySuppressionRule rule, DateTimeOffset now) =>
        rule.IsActive && (rule.ExpiresAt is null || rule.ExpiresAt.Value > now);

    public static bool Matches(SecuritySuppressionRule rule, SecurityFinding finding)
    {
        if (string.IsNullOrWhiteSpace(rule.MatchValue)) return false;

        // Asset scoping: null/empty = fleet-wide; otherwise exact asset match.
        if (!string.IsNullOrWhiteSpace(rule.AssetId) &&
            !string.Equals(rule.AssetId.Trim(), finding.AssetId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var value = rule.MatchValue.Trim();

        return rule.MatchType.ToLowerInvariant() switch
        {
            "fingerprint" => string.Equals(finding.Fingerprint, value, StringComparison.Ordinal),
            "cve" => !string.IsNullOrWhiteSpace(finding.CveId) &&
                     string.Equals(finding.CveId, value, StringComparison.OrdinalIgnoreCase),
            "advisory" => !string.IsNullOrWhiteSpace(finding.AdvisoryId) &&
                          string.Equals(finding.AdvisoryId, value, StringComparison.OrdinalIgnoreCase),
            "package" => !string.IsNullOrWhiteSpace(finding.PackageName) &&
                         string.Equals(finding.PackageName, value, StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    /// <summary>
    /// Selects the highest-precedence active rule matching the finding, or null.
    /// </summary>
    public static SecuritySuppressionRule? SelectBestMatch(
        SecurityFinding finding,
        IEnumerable<SecuritySuppressionRule> rules,
        DateTimeOffset now)
    {
        SecuritySuppressionRule? best = null;
        var bestPrecedence = int.MaxValue;
        var bestScoped = false;

        foreach (var rule in rules)
        {
            if (!IsRuleActive(rule, now)) continue;
            if (!Matches(rule, finding)) continue;

            var precedence = Array.IndexOf(MatchTypePrecedence, rule.MatchType.ToLowerInvariant());
            if (precedence < 0) continue;

            var scoped = !string.IsNullOrWhiteSpace(rule.AssetId);
            if (precedence < bestPrecedence || (precedence == bestPrecedence && scoped && !bestScoped))
            {
                best = rule;
                bestPrecedence = precedence;
                bestScoped = scoped;
            }
        }

        return best;
    }

    public static bool IsValidMatchType(string? matchType) =>
        !string.IsNullOrWhiteSpace(matchType) && MatchTypePrecedence.Contains(matchType.Trim().ToLowerInvariant());
}