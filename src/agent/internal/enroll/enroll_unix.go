//go:build !windows

package enroll

import (
	"context"
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"time"
)

const serviceUnitPath = "/etc/systemd/system/controlplane-agent.service"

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

	// Write atomically: temp file in the SAME directory as the target unit.
	// /tmp is frequently a separate filesystem (tmpfs), where os.Rename fails
	// with EXDEV, and a world-readable 0644 temp file there would leak the raw
	// token to every local user (review #3). os.CreateTemp creates the file
	// 0600 owned by the agent; we then restore the unit's original mode before
	// the atomic rename.
	originalMode := os.FileMode(0o644)
	if stat, err := os.Stat(serviceUnitPath); err == nil {
		originalMode = stat.Mode().Perm()
	}

	tmpFile, err := os.CreateTemp(filepath.Dir(serviceUnitPath), ".controlplane-agent-unit-*")
	if err != nil {
		return fmt.Errorf("failed to create temp unit file: %w", err)
	}
	tmpPath := tmpFile.Name()
	writeErr := func() error {
		if _, err := tmpFile.WriteString(strings.Join(newLines, "\n")); err != nil {
			return err
		}
		if err := tmpFile.Sync(); err != nil {
			return err
		}
		return tmpFile.Close()
	}()
	if writeErr != nil {
		_ = tmpFile.Close()
		_ = os.Remove(tmpPath)
		return fmt.Errorf("failed to write temp unit file: %w", writeErr)
	}

	if err := os.Chmod(tmpPath, originalMode); err != nil {
		_ = os.Remove(tmpPath)
		return fmt.Errorf("failed to set unit file mode: %w", err)
	}

	if err := os.Rename(tmpPath, serviceUnitPath); err != nil {
		_ = os.Remove(tmpPath)
		return fmt.Errorf("failed to rename temp unit file: %w", err)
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
	// Parse ExecStart= line and replace/append --token.
	// Use Go string manipulation instead of sed to avoid shell injection.
	//
	// --hub-url / --node-id updates are honored in place when provided, so
	// re-enrollment against a moved hub keeps the unit consistent; unknown
	// flags are preserved untouched.

	replaceFlagValue := func(src, flag, value string) (string, bool) {
		flagSpace := flag + " "
		idx := strings.Index(src, flagSpace)
		if idx >= 0 {
			rest := src[idx+len(flagSpace):]
			valueEnd := strings.IndexAny(rest, " \t")
			if valueEnd < 0 {
				valueEnd = len(rest)
			}
			out := src[:idx+len(flagSpace)] + value
			if valueEnd < len(rest) {
				out += rest[valueEnd:]
			}
			return out, true
		}
		flagEq := flag + "="
		idx = strings.Index(src, flagEq)
		if idx >= 0 {
			rest := src[idx+len(flagEq):]
			valueEnd := strings.IndexAny(rest, " \t")
			if valueEnd < 0 {
				valueEnd = len(rest)
			}
			out := src[:idx+len(flagEq)] + value
			if valueEnd < len(rest) {
				out += rest[valueEnd:]
			}
			return out, true
		}
		return src, false
	}

	newLine := line
	var tokenFound bool
	newLine, tokenFound = replaceFlagValue(newLine, "--token", token)
	if !tokenFound {
		// Token flag not found - append it before any trailing whitespace.
		trimmed := strings.TrimRight(newLine, " \t")
		newLine = trimmed + " --token " + token
	}
	if hubURL != "" {
		newLine, _ = replaceFlagValue(newLine, "--hub-url", hubURL)
	}
	if nodeID != "" {
		newLine, _ = replaceFlagValue(newLine, "--node-id", nodeID)
	}
	return newLine, true, nil
}

func scheduleDelayedRestart(delay time.Duration) error {
	// Use systemd-run to create a transient unit that survives parent exit.
	// This mirrors the pattern in runner/detached_unix.go. The script itself
	// contains NO secrets (just sleep + restart) and removes itself on exit.

	script := fmt.Sprintf("#!/bin/sh\nsleep %d\nsystemctl restart controlplane-agent\nrm -f \"$0\"\n", int(delay.Seconds()))

	tmpFile, err := os.CreateTemp("", "controlplane-restart-*.sh")
	if err != nil {
		return fmt.Errorf("failed to write restart script: %w", err)
	}
	scriptPath := tmpFile.Name()
	if _, err := tmpFile.WriteString(script); err != nil {
		_ = tmpFile.Close()
		_ = os.Remove(scriptPath)
		return fmt.Errorf("failed to write restart script: %w", err)
	}
	if err := tmpFile.Chmod(0o700); err != nil {
		_ = tmpFile.Close()
		_ = os.Remove(scriptPath)
		return fmt.Errorf("failed to set restart script mode: %w", err)
	}
	if err := tmpFile.Close(); err != nil {
		_ = os.Remove(scriptPath)
		return fmt.Errorf("failed to write restart script: %w", err)
	}

	// Launch via systemd-run with --collect to clean up after completion
	cmd := exec.Command("systemd-run", "--collect", "--property=KillMode=process", scriptPath)
	if err := cmd.Start(); err != nil {
		// Fallback to setsid if systemd-run not available
		cmd = exec.Command("setsid", scriptPath)
		if err := cmd.Start(); err != nil {
			_ = os.Remove(scriptPath)
			return fmt.Errorf("failed to schedule restart: %w", err)
		}
	}

	// Don't wait - let it run detached (the script self-removes)
	return nil
}