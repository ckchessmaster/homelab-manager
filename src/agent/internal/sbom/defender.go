package sbom

import (
	"strings"
)

// Defender exclusion telemetry — READ-ONLY status values reported in the
// chunk metadata (defenderExclusionStatus). The agent NEVER calls
// Add-MpPreference or modifies Defender at runtime; only the install
// script's explicit -ExcludeTempDirFromDefender switch touches Defender, and
// even then only for the dedicated temp dir.
const (
	// DefenderStatusPresent means the dedicated temp dir IS in the Defender
	// ExclusionPath list.
	DefenderStatusPresent = "Present"
	// DefenderStatusAbsent means Defender is running but the dir is NOT
	// excluded.
	DefenderStatusAbsent = "Absent"
	// DefenderStatusUnknown means the check could not complete (Defender
	// unavailable, timed out, or unexpected output).
	DefenderStatusUnknown = "Unknown"
	// DefenderStatusNotApplicable means the platform has no Defender
	// (non-Windows hosts).
	DefenderStatusNotApplicable = "NotApplicable"
)

// parseDefenderExclusionOutput is the pure parser for the ExclusionPath list
// printed by `Get-MpPreference`. It reports whether target (normalized,
// case-insensitive) appears among the exclusion paths. Pure and unit-tested
// on every OS; the PowerShell invocation itself is Windows-only.
func parseDefenderExclusionOutput(output, target string) string {
	normalizedTarget := strings.ToLower(strings.TrimSpace(target))
	normalizedTarget = strings.ReplaceAll(normalizedTarget, `\`, `/`)
	normalizedTarget = strings.TrimSuffix(normalizedTarget, "/")
	if normalizedTarget == "" {
		return DefenderStatusUnknown
	}

	for _, line := range strings.Split(output, "\n") {
		line = strings.TrimSpace(strings.Trim(line, "\r"))
		if line == "" {
			continue
		}
		// Normalize both separator styles and trailing separators.
		entry := strings.ToLower(strings.ReplaceAll(line, `\`, `/`))
		entry = strings.TrimSuffix(entry, "/")
		if entry == "" {
			continue
		}
		if entry == normalizedTarget {
			return DefenderStatusPresent
		}
	}

	return DefenderStatusAbsent
}
