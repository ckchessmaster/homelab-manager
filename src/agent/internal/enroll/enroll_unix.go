//go:build !windows

package enroll

import (
	"context"
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"strings"
	"time"
)

const (
	serviceUnitPath = "/etc/systemd/system/controlplane-agent.service"
	tempFilePattern = "/tmp/controlplane-agent.service.*"
)

func stageTokenAndScheduleRestart(ctx context.Context, token, hubURL, nodeID string) error {
	if err := validateToken(token); err != nil {
		return err
	}

	// Read current service definition
	content, err := os.ReadFile(serviceUnitPath)
	if err != nil {
		return fmt.Errorf("failed to read service unit: %w", err)
	}

	lines := strings.Split(string(content), "\n")
	var newLines []string
	tokenReplaced := false

	// Find and update ExecStart line
	for _, line := range lines {
		if strings.HasPrefix(strings.TrimSpace(line), "ExecStart=") {
			updatedLine, replaced, err := updateExecStart(line, token, hubURL, nodeID)
			if err != nil {
				return fmt.Errorf("failed to update ExecStart: %w", err)
			}
			newLines = append(newLines, updatedLine)
			tokenReplaced = replaced
		} else {
			newLines = append(newLines, line)
		}
	}

	if !tokenReplaced {
		return fmt.Errorf("no ExecStart line found in service unit")
	}

	// Write atomically: temp file + rename
	tmpFile := filepath.Join("/tmp", fmt.Sprintf("controlplane-agent.service.%d", time.Now().Unix()))
	if err := os.WriteFile(tmpFile, []byte(strings.Join(newLines, "\n")), 0644); err != nil {
		return fmt.Errorf("failed to write temp file: %w", err)
	}

	if err := os.Rename(tmpFile, serviceUnitPath); err != nil {
		os.Remove(tmpFile)
		return fmt.Errorf("failed to rename temp file: %w", err)
	}

	// Daemon reload
	reloadCmd := exec.CommandContext(ctx, "systemctl", "daemon-reload")
	if err := reloadCmd.Run(); err != nil {
		return fmt.Errorf("daemon-reload failed: %w", err)
	}

	// Schedule detached delayed restart via systemd-run
	return scheduleDelayedRestart(2 * time.Second)
}

func updateExecStart(line, token, hubURL, nodeID string) (string, bool, error) {
	// Parse ExecStart= line and replace/append --token
	// Use Go string manipulation instead of sed to avoid shell injection

	// Find --token argument and replace value
	tokenFlag := "--token "
	tokenIndex := strings.Index(line, tokenFlag)
	if tokenIndex >= 0 {
		// Find the end of the token value (next space or end of line)
		rest := line[tokenIndex+len(tokenFlag):]
		valueEnd := strings.IndexAny(rest, " \t")
		if valueEnd < 0 {
			valueEnd = len(rest)
		}

		// Rebuild line with new token
		newLine := line[:tokenIndex+len(tokenFlag)] + token
		if valueEnd < len(rest) {
			newLine += rest[valueEnd:]
		}
		return newLine, true, nil
	}

	// Token flag not found - append it before any trailing whitespace
	trimmed := strings.TrimRight(line, " \t")
	newLine := trimmed + " --token " + token
	return newLine, true, nil
}

func scheduleDelayedRestart(delay time.Duration) error {
	// Use systemd-run to create a transient unit that survives parent exit
	// This mirrors the pattern in runner/detached_unix.go

	script := fmt.Sprintf(`#!/bin/sh
sleep %d
systemctl restart controlplane-agent
`, int(delay.Seconds()))

	tmpScript := filepath.Join("/tmp", fmt.Sprintf("controlplane-restart-%d.sh", time.Now().Unix()))
	if err := os.WriteFile(tmpScript, []byte(script), 0755); err != nil {
		return fmt.Errorf("failed to write restart script: %w", err)
	}

	// Launch via systemd-run with --collect to clean up after completion
	cmd := exec.Command("systemd-run", "--collect", "--property=KillMode=process", tmpScript)
	if err := cmd.Start(); err != nil {
		// Fallback to setsid if systemd-run not available
		cmd = exec.Command("setsid", tmpScript)
		if err := cmd.Start(); err != nil {
			return fmt.Errorf("failed to schedule restart: %w", err)
		}
	}

	// Don't wait - let it run detached
	return nil
}

func findServiceUnit() (string, error) {
	// Try standard location first
	if _, err := os.Stat(serviceUnitPath); err == nil {
		return serviceUnitPath, nil
	}

	// Search in common systemd locations
	patterns := []string{
		"/etc/systemd/system/*.service",
		"/usr/lib/systemd/system/*.service",
	}

	for _, pattern := range patterns {
		matches, err := filepath.Glob(pattern)
		if err != nil {
			continue
		}
		for _, match := range matches {
			if strings.Contains(match, "controlplane") {
				return match, nil
			}
		}
	}

	return "", fmt.Errorf("controlplane-agent.service not found")
}

// compile-time check to ensure regexp is used (if needed later)
var _ = regexp.MustCompile