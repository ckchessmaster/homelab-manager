package runner

import (
	"strings"
	"testing"
)

// TestBuildWindowsWrapperScript_UnbufferedOutput guards the real-time log streaming fix:
// the wrapper must open output.log with an explicit 1-byte FileStream buffer so progress
// lines are flushed to disk immediately instead of being withheld by .NET's default
// 4096-byte buffer until process exit (which made long Windows upgrades look hung).
func TestBuildWindowsWrapperScript_UnbufferedOutput(t *testing.T) {
	script := buildWindowsWrapperScript(`C:\ProgramData\ControlPlaneAgent\jobs\job-1`, "powershell.exe", `-NoProfile -Command "echo hi"`)

	if strings.Contains(script, "[System.IO.File]::Open(") {
		t.Errorf("expected buffered [System.IO.File]::Open to be replaced by an unbuffered FileStream, got:\n%s", script)
	}

	want := "New-Object System.IO.FileStream($outLog, [System.IO.FileMode]::Append, [System.IO.FileAccess]::Write, [System.IO.FileShare]::ReadWrite, 1)"
	if !strings.Contains(script, want) {
		t.Errorf("expected 1-byte buffered FileStream (%q) for real-time flushing, got:\n%s", want, script)
	}

	// The rest of the wrapper contract must be preserved.
	for _, wantLine := range []string{
		"$syncFs = [System.IO.Stream]::Synchronized($fs)",
		"$tOut = $proc.StandardOutput.BaseStream.CopyToAsync($syncFs)",
		"$tErr = $proc.StandardError.BaseStream.CopyToAsync($syncFs)",
		"$proc.WaitForExit()",
		"$syncFs.Flush()",
		"$syncFs.Dispose()",
		"Set-Content -Path $pidTmp -Value $PID -Encoding Ascii",
		"Move-Item -Path $pidTmp -Destination $pidFile -Force",
		"Move-Item -Path $ecTmp -Destination $ecFile -Force",
		"exit $exitCode",
	} {
		if !strings.Contains(script, wantLine) {
			t.Errorf("expected wrapper script to contain %q, got:\n%s", wantLine, script)
		}
	}
}

// TestBuildWindowsWrapperScript_EscapesSingleQuotes ensures job dir paths, the command,
// and the composed argument string are safely embedded in PowerShell single-quoted literals.
func TestBuildWindowsWrapperScript_EscapesSingleQuotes(t *testing.T) {
	script := buildWindowsWrapperScript(`C:\jobs\it's`, "cmd's.exe", `arg with 'quotes'`)

	for _, want := range []string{
		`$jobDir = 'C:\jobs\it''s'`,
		`$psi.FileName = 'cmd''s.exe'`,
		`$psi.Arguments = 'arg with ''quotes'''`,
	} {
		if !strings.Contains(script, want) {
			t.Errorf("expected wrapper script to contain %q, got:\n%s", want, script)
		}
	}
}

func TestPsSingleQuote(t *testing.T) {
	tests := []struct {
		input string
		want  string
	}{
		{"plain", "'plain'"},
		{"it's", "'it''s'"},
		{``, "''"},
		{`C:\ProgramData\ControlPlaneAgent\jobs`, `'C:\ProgramData\ControlPlaneAgent\jobs'`},
	}

	for _, tt := range tests {
		if got := psSingleQuote(tt.input); got != tt.want {
			t.Errorf("psSingleQuote(%q) = %q, want %q", tt.input, got, tt.want)
		}
	}
}