//go:build windows

package enroll

import (
	"context"
	"fmt"
	"os"
	"os/exec"
	"syscall"
	"time"

	"golang.org/x/sys/windows"
)

const serviceName = "ControlPlaneAgent"

func stageTokenAndScheduleRestart(ctx context.Context, token, hubURL, nodeID string) error {
	if err := validateToken(token); err != nil {
		return err
	}

	// Best effort: read the CURRENT service binPath so every existing flag
	// (--insecure, custom args, ...) survives the rewrite (review #2). When
	// `sc.exe qc` output cannot be parsed (localized Windows), fall back to
	// the running executable path and rebuild the credential flags only.
	existing := ""
	if out, err := exec.CommandContext(ctx, "sc.exe", "qc", serviceName).Output(); err == nil {
		existing = ParseBinaryPathName(string(out))
	}
	if existing == "" {
		exePath, err := os.Executable()
		if err != nil || exePath == "" {
			return fmt.Errorf("failed to determine executable path and service binPath")
		}
		existing = exePath
		if hubURL != "" {
			existing += " --hub-url " + hubURL
		}
		if nodeID != "" {
			existing += " --node-id " + nodeID
		}
	}

	// Merge the new token in place, preserving all other flags.
	newCmd, err := MergeServiceArgs(existing, token, hubURL, nodeID)
	if err != nil {
		return fmt.Errorf("failed to merge service command line: %w", err)
	}

	// Update service configuration via sc.exe. The "binPath= <value>" pair is
	// passed as ONE argument: Go's exec quoting escapes it for the Win32
	// parser, which is exactly what sc.exe expects. Never pre-wrap the whole
	// line in quotes (that double-wraps and corrupts ImagePath).
	// Note: we never log the full command line or token!
	// (Run() instead of capturing output: sc.exe failure text could echo the
	// command line, which contains the raw token.)
	scCmd := exec.CommandContext(ctx, "sc.exe", "config", serviceName, "binPath= "+newCmd)
	if err := scCmd.Run(); err != nil {
		return fmt.Errorf("sc.exe config failed: %w", err)
	}

	// Schedule detached delayed restart
	return scheduleDelayedRestart(2 * time.Second)
}

func scheduleDelayedRestart(delay time.Duration) error {
	// Build PowerShell command for delayed restart
	psCommand := fmt.Sprintf("Start-Sleep -Seconds %d; Restart-Service %s -Force", int(delay.Seconds()), serviceName)

	cmd := exec.Command("powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", psCommand)
	// CREATE_NO_WINDOW (not DETACHED_PROCESS): Windows PowerShell 5.1 requires
	// a console host to initialize — mirrors runner/detached_windows.go.
	cmd.SysProcAttr = &syscall.SysProcAttr{
		CreationFlags: windows.CREATE_NEW_PROCESS_GROUP | windows.CREATE_NO_WINDOW,
	}

	if err := cmd.Start(); err != nil {
		return fmt.Errorf("failed to schedule restart: %w", err)
	}

	// Reap the child so it does not linger as a zombie handle.
	go func() { _ = cmd.Wait() }()

	// Don't wait - let it run detached
	return nil
}