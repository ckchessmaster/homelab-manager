//go:build !windows

package sbom

import (
	"context"
)

// CheckDefenderExclusionStatus reports whether dirPath is in the Microsoft
// Defender exclusion list. On non-Windows platforms the check is
// NotApplicable; the agent NEVER modifies Defender settings (no
// Add-MpPreference from the agent binary — only the install script's explicit
// -ExcludeTempDirFromDefender switch touches Defender, and even then only for
// the dedicated temp dir).
func CheckDefenderExclusionStatus(_ context.Context, _ string) string {
	return DefenderStatusNotApplicable
}
