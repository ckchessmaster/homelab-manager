//go:build windows

package enroll

import (
	"context"
	"fmt"
	"os"
	"os/exec"
	"strings"
	"time"

	"controlplane-agent/internal/runner"
)

const serviceName = "ControlPlaneAgent"

func stageTokenAndScheduleRestart(ctx context.Context, token, hubURL, nodeID string) error {
	if err := validateToken(token); err != nil {
		return err
	}

	// Get current executable path (fallback to service ImagePath)
	exePath, err := getExecutablePath()
	if err != nil {
		return fmt.Errorf("failed to determine executable path: %w", err)
	}

	// Build new binPath with updated token
	newBinPath := buildWindowsBinPath(exePath, token, hubURL, nodeID)

	// Update service configuration via sc.exe
	// Note: We never log the full command line or token!
	scCmd := exec.CommandContext(ctx, "sc.exe", "config", serviceName, "binPath=", newBinPath)
	if err := scCmd.Run(); err != nil {
		return fmt.Errorf("sc.exe config failed: %w", err)
	}

	// Schedule detached delayed restart
	return scheduleDelayedRestart(2 * time.Second)
}

func getExecutablePath() (string, error) {
	// Try os.Executable() first
	exePath, err := os.Executable()
	if err == nil {
		return exePath, nil
	}

	// Fallback: query service ImagePath via sc.exe qc
	// (simplified - in production you'd parse the output)
	return `C:\Program Files\ControlPlaneAgent\controlplane-agent.exe`, nil
}

func buildWindowsBinPath(exePath, token, hubURL, nodeID string) string {
	// Build quoted command line matching NodeAdoptionService pattern
	// Format: "path\to\exe.exe" --hub-url "url" --token "token" --node-id "guid"
	var parts []string

	// Escape the executable path (wrap in quotes if it contains spaces)
	if strings.Contains(exePath, " ") {
		parts = append(parts, fmt.Sprintf(`"%s"`, exePath))
	} else {
		parts = append(parts, exePath)
	}

	if hubURL != "" {
		parts = append(parts, "--hub-url", fmt.Sprintf(`"%s"`, hubURL))
	}

	parts = append(parts, "--token", fmt.Sprintf(`"%s"`, token))

	if nodeID != "" {
		parts = append(parts, "--node-id", fmt.Sprintf(`"%s"`, nodeID))
	}

	// Join with spaces and wrap the whole thing in quotes for sc.exe
	binPath := strings.Join(parts, " ")
	return fmt.Sprintf(`"%s"`, binPath)
}

func scheduleDelayedRestart(delay time.Duration) error {
	// Build PowerShell command for delayed restart
	psCommand := fmt.Sprintf(`Start-Sleep -Seconds %d; Restart-Service %s -Force`, int(delay.Seconds()), serviceName)

	// Use Windows detached process flags to ensure PowerShell survives parent exit
	// These flags match runner/detached_windows.go
	cmd := exec.Command("powershell.exe", "-NoProfile", "-NonInteractive", "-Command", psCommand)
	cmd.SysProcAttr = &runner.WindowsDetachedProcessAttributes

	if err := cmd.Start(); err != nil {
		return fmt.Errorf("failed to schedule restart: %w", err)
	}

	// Don't wait - let it run detached
	return nil
}