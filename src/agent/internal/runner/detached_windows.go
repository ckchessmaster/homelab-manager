//go:build windows

package runner

import (
	"context"
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"strconv"
	"strings"
	"syscall"
	"time"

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

func launchDetached(jobDir, sanitizedID, command string, args []string) (int, string, string, error) {
	runScriptPath := filepath.Join(jobDir, "run.ps1")
	escapedArgs := windows.ComposeCommandLine(args)
	script := buildWindowsWrapperScript(jobDir, command, escapedArgs)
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

// launchDetachedScript starts a remediation script detached from the agent
// process: a run_script.ps1 wrapper launches the resolved shell
// (powershell.exe / pwsh.exe) with the script file, captures stdout/stderr
// into separate 1-byte-buffered log files, enforces the timeout watchdog
// (taskkill /T /F on the child tree), and deletes the script file on exit.
func launchDetachedScript(jobDir, sanitizedID string, launch scriptLaunch) (int, string, string, error) {
	_ = sanitizedID // unit names are Unix-only; Windows jobs are plain PIDs

	escapedShellArgs := windows.ComposeCommandLine([]string{
		"-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", launch.ScriptPath,
	})

	runScriptPath := filepath.Join(jobDir, "run_script.ps1")
	script := buildWindowsScriptWrapperScript(
		jobDir, launch.ShellBin, launch.ScriptPath, escapedShellArgs,
		launch.TimeoutSeconds, launch.SeparateStreams, launch.CleanupScriptOnExit)
	if err := os.WriteFile(runScriptPath, []byte(script), 0o700); err != nil {
		return 0, "", "", fmt.Errorf("failed to write run_script.ps1: %w", err)
	}

	cmd := exec.Command("powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", runScriptPath)
	// CREATE_NO_WINDOW (not DETACHED_PROCESS): Windows PowerShell 5.1 requires a
	// console host to initialize and silently exits without running -File under
	// DETACHED_PROCESS (same rationale as launchDetached).
	cmd.SysProcAttr = &syscall.SysProcAttr{
		CreationFlags: windows.CREATE_NEW_PROCESS_GROUP | windows.CREATE_NO_WINDOW,
	}

	if err := cmd.Start(); err != nil {
		return 0, "", "", fmt.Errorf("failed to start detached PowerShell script process: %w", err)
	}

	pid := cmd.Process.Pid
	go func() {
		_ = cmd.Wait()
	}()

	return pid, "", "powershell-script-detached", nil
}

// killDetachedTree terminates a detached script's FULL process tree with
// `taskkill /PID <pid> /T /F` (operator CANCEL_COMMAND). The DetachedRunner
// writes the 'cancelled' marker BEFORE calling this, so polls converge to
// state 'cancelled' even though /F prevents exit_code from being written.
func killDetachedTree(pid int, unitName string) (bool, error) {
	_ = unitName // systemd units are Unix-only
	if pid <= 0 {
		return false, nil
	}

	ctx, cancel := context.WithTimeout(context.Background(), 15*time.Second)
	defer cancel()

	out, err := exec.CommandContext(ctx, "taskkill.exe", "/PID", strconv.Itoa(pid), "/T", "/F").CombinedOutput()
	if err != nil {
		combined := strings.ToLower(string(out))
		if strings.Contains(combined, "not found") {
			// Process already exited: cancellation succeeded vacuously.
			return true, nil
		}
		return false, fmt.Errorf("taskkill /PID %d /T /F failed: %v (%s)", pid, err, strings.TrimSpace(string(out)))
	}
	return true, nil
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
