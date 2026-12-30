namespace ControlPlane.Api.Features.Agents;

/// <summary>
/// Allocation-light SemVer 2.0.0 comparator for agent version gating.
/// </summary>
public static class AgentVersionComparer
{
    /// <summary>
    /// Parsed version. <see cref="Revision"/> carries an optional 4th numeric segment
    /// (0 when absent) and participates in ordering so 1.2.3.1 &lt; 1.2.3.2 instead of comparing equal.
    /// </summary>
    public readonly record struct SemVersion(int Major, int Minor, int Patch, int Revision, string? Prerelease);

    public static bool TryParse(string? raw, out SemVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var s = raw.Trim();
        if (s.StartsWith('v') || s.StartsWith('V'))
        {
            s = s[1..];
        }

        // Strip build metadata (+...)
        var plusIdx = s.IndexOf('+');
        if (plusIdx >= 0)
        {
            s = s[..plusIdx];
        }

        string? prerelease = null;
        var dashIdx = s.IndexOf('-');
        if (dashIdx >= 0)
        {
            prerelease = s[(dashIdx + 1)..];
            if (string.IsNullOrEmpty(prerelease))
            {
                return false;
            }
            s = s[..dashIdx];
        }

        var parts = s.Split('.');
        if (parts.Length < 3 || parts.Length > 4)
        {
            return false;
        }

        if (!int.TryParse(parts[0], out var major) || major < 0 ||
            !int.TryParse(parts[1], out var minor) || minor < 0 ||
            !int.TryParse(parts[2], out var patch) || patch < 0)
        {
            return false;
        }

        var revision = 0;
        if (parts.Length == 4)
        {
            if (!int.TryParse(parts[3], out revision) || revision < 0)
            {
                return false;
            }
        }

        version = new SemVersion(major, minor, patch, revision, prerelease);
        return true;
    }

    /// <summary>
    /// Compares two SemVer strings. Returns &lt; 0 if left &lt; right, 0 if equal, &gt; 0 if left &gt; right,
    /// or null if either string cannot be parsed as SemVer.
    /// </summary>
    public static int? Compare(string? left, string? right)
    {
        if (!TryParse(left, out var l) || !TryParse(right, out var r))
        {
            return null;
        }

        var cmp = l.Major.CompareTo(r.Major);
        if (cmp != 0) return cmp;

        cmp = l.Minor.CompareTo(r.Minor);
        if (cmp != 0) return cmp;

        cmp = l.Patch.CompareTo(r.Patch);
        if (cmp != 0) return cmp;

        cmp = l.Revision.CompareTo(r.Revision);
        if (cmp != 0) return cmp;

        // Per SemVer 2.0.0: a version with prerelease has lower precedence than one without.
        if (l.Prerelease is null && r.Prerelease is null) return 0;
        if (l.Prerelease is null) return 1;
        if (r.Prerelease is null) return -1;

        var lIds = l.Prerelease.Split('.');
        var rIds = r.Prerelease.Split('.');
        var count = Math.Min(lIds.Length, rIds.Length);

        for (var i = 0; i < count; i++)
        {
            var lIsNum = long.TryParse(lIds[i], out var lNum);
            var rIsNum = long.TryParse(rIds[i], out var rNum);

            if (lIsNum && rIsNum)
            {
                cmp = lNum.CompareTo(rNum);
            }
            else if (lIsNum)
            {
                // Numeric identifiers always have lower precedence than non-numeric identifiers.
                cmp = -1;
            }
            else if (rIsNum)
            {
                cmp = 1;
            }
            else
            {
                cmp = string.Compare(lIds[i], rIds[i], StringComparison.Ordinal);
            }

            if (cmp != 0) return cmp;
        }

        return lIds.Length.CompareTo(rIds.Length);
    }

    /// <summary>
    /// Returns true only when both versions parse as SemVer and candidate is strictly newer than current.
    /// </summary>
    public static bool IsStrictlyNewer(string? candidate, string? current)
    {
        var cmp = Compare(current, candidate);
        return cmp.HasValue && cmp.Value < 0;
    }
}
