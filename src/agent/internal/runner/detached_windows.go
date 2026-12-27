//go:build windows

package runner

import (
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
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
