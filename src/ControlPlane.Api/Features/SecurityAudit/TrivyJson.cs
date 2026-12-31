using System.Text.Json;

namespace ControlPlane.Api.Features.SecurityAudit;

/// <summary>
/// Shared defensive helpers for parsing Trivy CLI JSON output (image, sbom, and
/// k8s misconfig report shapes) and Trivy Operator VulnerabilityReport payloads.
/// Property casing varies between Trivy versions ('CVSS' vs 'cvss', 'VulnerabilityID'
/// vs 'vulnerabilityID'), so every lookup tries both forms.
/// </summary>
internal static class TrivyJson
{
    /// <summary>
    /// Returns the first string property found among <paramref name="names"/> (case-sensitive
    /// alternatives), or null when none is present as a string.
    /// </summary>
    public static string? GetProp(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                return prop.GetString();
            }
        }

        return null;
    }

    internal static bool IsCvssMetricName(string name) =>
        name.Equals("V3Score", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("V40Score", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("score", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Extracts a numeric CVSS base score (0.0-10.0) from a Trivy vulnerability entry.
    /// Prefers the NVD source score; otherwise returns the highest score across all
    /// available sources (nvd/ghsa/redhat/microsoft), checking both V3Score and
    /// V40Score. Also honors a bare numeric 'score' property emitted by some
    /// Trivy Operator payloads. Returns null when no usable score exists.
    /// </summary>
    public static double? ExtractCvssScore(JsonElement vuln)
    {
        if (vuln.ValueKind != JsonValueKind.Object) return null;

        if ((vuln.TryGetProperty("CVSS", out var cvss) || vuln.TryGetProperty("cvss", out cvss)) &&
            cvss.ValueKind == JsonValueKind.Object)
        {
            double? nvdScore = null;
            double? best = null;

            foreach (var source in cvss.EnumerateObject())
            {
                if (source.Value.ValueKind != JsonValueKind.Object) continue;

                foreach (var metric in source.Value.EnumerateObject())
                {
                    if (!IsCvssMetricName(metric.Name))
                    {
                        continue;
                    }

                    if (metric.Value.ValueKind != JsonValueKind.Number) continue;

                    var score = metric.Value.GetDouble();
                    if (score < 0.0 || score > 10.0) continue;

                    best = best.HasValue ? Math.Max(best.Value, score) : score;

                    if (source.Name.Equals("nvd", StringComparison.OrdinalIgnoreCase))
                    {
                        nvdScore = nvdScore.HasValue ? Math.Max(nvdScore.Value, score) : score;
                    }
                }
            }

            if (nvdScore.HasValue) return nvdScore;
            if (best.HasValue) return best;
        }

        // Trivy Operator / summary payloads sometimes carry a flat numeric score.
        if (vuln.TryGetProperty("score", out var flat) && flat.ValueKind == JsonValueKind.Number)
        {
            var flatScore = flat.GetDouble();
            if (flatScore is >= 0.0 and <= 10.0) return flatScore;
        }

        return null;
    }
}