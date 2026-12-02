//go:build windows

package runner

import (
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"syscall"

	"golang.org/x/sys/windows"
)

func defaultDetachedBaseDir() string {
	programData := os.Getenv("ProgramData")
	if programData == "" {
		programData = `C:\ProgramData`
	}
	winDefault := filepath.Join(programData, "ControlPlaneAgent", "jobs")
	if ensureWritableDir(winDefault) {
		return winDefault
	}
	fallback := filepath.Join(os.TempDir(), "controlplane-agent-jobs")
	_ = os.MkdirAll(fallback, 0o700)
	return fallback
}

func psSingleQuote(s string) string {
	return "'" + strings.ReplaceAll(s, "'", "''") + "'"
}

func buildWindowsWrapperScript(jobDir, command string, args []string) string {
	escapedArgs := windows.ComposeCommandLine(args)

	var b strings.Builder
	b.WriteString("$ErrorActionPreference = 'Stop'\n")
	b.WriteString("$jobDir = " + psSingleQuote(jobDir) + "\n")
	b.WriteString("$pidTmp = Join-Path $jobDir 'pid.tmp'\n")
	b.WriteString("$pidFile = Join-Path $jobDir 'pid'\n")
	b.WriteString("Set-Content -Path $pidTmp -Value $PID -Encoding Ascii\n")
	b.WriteString("Move-Item -Path $pidTmp -Destination $pidFile -Force\n")
	b.WriteString("$outLog = Join-Path $jobDir 'output.log'\n")
	b.WriteString("$fs = [System.IO.File]::Open($outLog, [System.IO.FileMode]::Append, [System.IO.FileAccess]::Write, [System.IO.FileShare]::ReadWrite)\n")
	b.WriteString("$syncFs = [System.IO.Stream]::Synchronized($fs)\n")
	b.WriteString("$exitCode = 1\n")
	b.WriteString("try {\n")
	b.WriteString("    $psi = New-Object System.Diagnostics.ProcessStartInfo\n")
	b.WriteString("    $psi.FileName = " + psSingleQuote(command) + "\n")
	b.WriteString("    $psi.Arguments = " + psSingleQuote(escapedArgs) + "\n")
	b.WriteString("    $psi.UseShellExecute = $false\n")
	b.WriteString("    $psi.RedirectStandardOutput = $true\n")
	b.WriteString("    $psi.RedirectStandardError = $true\n")
	b.WriteString("    $psi.CreateNoWindow = $true\n")
	b.WriteString("    $proc = [System.Diagnostics.Process]::Start($psi)\n")
	b.WriteString("    $tOut = $proc.StandardOutput.BaseStream.CopyToAsync($syncFs)\n")
	b.WriteString("    $tErr = $proc.StandardError.BaseStream.CopyToAsync($syncFs)\n")
	b.WriteString("    $proc.WaitForExit()\n")
	b.WriteString("    [System.Threading.Tasks.Task]::WaitAll(@($tOut, $tErr))\n")
	b.WriteString("    $syncFs.Flush()\n")
	b.WriteString("    $exitCode = [int]$proc.ExitCode\n")
	b.WriteString("} catch {\n")
	b.WriteString("    $errBytes = [System.Text.Encoding]::UTF8.GetBytes(($_ | Out-String))\n")
	b.WriteString("    $syncFs.Write($errBytes, 0, $errBytes.Length)\n")
	b.WriteString("    $syncFs.Flush()\n")
	b.WriteString("    $exitCode = 1\n")
	b.WriteString("} finally {\n")
	b.WriteString("    $syncFs.Dispose()\n")
	b.WriteString("}\n")
	b.WriteString("$ecTmp = Join-Path $jobDir 'exit_code.tmp'\n")
	b.WriteString("$ecFile = Join-Path $jobDir 'exit_code'\n")
	b.WriteString("Set-Content -Path $ecTmp -Value \"$exitCode\" -Encoding Ascii\n")
	b.WriteString("Move-Item -Path $ecTmp -Destination $ecFile -Force\n")
	b.WriteString("exit $exitCode\n")
	return b.String()
}

func launchDetached(jobDir, sanitizedID, command string, args []string) (int, string, string, error) {
	runScriptPath := filepath.Join(jobDir, "run.ps1")
	script := buildWindowsWrapperScript(jobDir, command, args)
	if err := os.WriteFile(runScriptPath, []byte(script), 0o700); err != nil {
		return 0, "", "", fmt.Errorf("failed to write run.ps1: %w", err)
	}

	cmd := exec.Command("powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", runScriptPath)
	// Use CREATE_NO_WINDOW instead of DETACHED_PROCESS: Windows PowerShell 5.1 requires a
	// console host to initialize and silently exits without running -File under DETACHED_PROCESS.
	// CREATE_NO_WINDOW gives the child its own hidden, independent console so it survives parent exit.
	cmd.SysProcAttr = &syscall.SysProcAttr{
		CreationFlags: windows.CREATE_NEW_PROCESS_GROUP | windows.CREATE_NO_WINDOW,
	}

	if err := cmd.Start(); err != nil {
		return 0, "", "", fmt.Errorf("failed to start detached PowerShell process: %w", err)
	}

	pid := cmd.Process.Pid
	go func() {
		_ = cmd.Wait()
	}()

	return pid, "", "powershell-detached", nil
}

func isSystemdUnitActive(unitName string) bool {
	return false
}

func isProcessAlive(pid int) bool {
	if pid <= 0 {
		return false
	}
	const stillActive = 259 // STILL_ACTIVE
	h, err := windows.OpenProcess(windows.PROCESS_QUERY_LIMITED_INFORMATION, false, uint32(pid))
	if err != nil {
		return false
	}
	defer windows.CloseHandle(h)

	var exitCode uint32
	if err := windows.GetExitCodeProcess(h, &exitCode); err != nil {
		return false
	}
	return exitCode == stillActive
}
