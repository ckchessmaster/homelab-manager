//go:build windows

package sbom

import (
	"context"
	"os/exec"
	"strings"
	"time"
)

// defenderCheckTimeout bounds the READ-ONLY Defender preference query. The
// agent NEVER calls Add-MpPreference or modifies Defender at runtime; only
// the install script's explicit -ExcludeTempDirFromDefender switch touches
// Defender, and even then only for the dedicated temp dir.
const defenderCheckTimeout = 10 * time.Second

// CheckDefenderExclusionStatus reports whether dirPath is in the Microsoft
// Defender ExclusionPath list, by querying Get-MpPreference read-only.
// Best-effort and non-fatal: any failure (Defender not installed, timeout,
// unexpected output) yields DefenderStatusUnknown and never blocks a chunk.
func CheckDefenderExclusionStatus(ctx context.Context, dirPath string) string {
	if strings.TrimSpace(dirPath) == "" {
		return DefenderStatusNotApplicable
	}

	powershell := "powershell.exe"
	if p, err := exec.LookPath("powershell.exe"); err == nil {
		powershell = p
	} else if p, err := exec.LookPath("pwsh.exe"); err == nil {
		powershell = p
	} else {
		return DefenderStatusUnknown
	}

	queryCtx, cancel := context.WithTimeout(ctx, defenderCheckTimeout)
	defer cancel()

	// -ErrorAction Stop + explicit list rendering: a missing Defender module
	// fails fast into Unknown instead of hanging or printing a table.
	script := `$ErrorActionPreference = 'Stop'; ` +
		`try { (Get-MpPreference).ExclusionPath | ForEach-Object { "$_" } } catch { exit 1 }`

	cmd := exec.CommandContext(queryCtx, powershell, "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script)
	out, err := cmd.Output()
	if err != nil {
		return DefenderStatusUnknown
	}

	return parseDefenderExclusionOutput(string(out), dirPath)
}
