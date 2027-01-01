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

// fallbackHubURL is accepted for signature symmetry with the Windows
// implementation but unused here: the installed systemd unit is always the
// authoritative source of the current flags (readable or the staging fails),
// so there is no "rebuild from scratch" path needing a fallback hub URL.
// An empty hubURL leaves the unit's existing --hub-url untouched.
func stageTokenAndScheduleRestart(ctx context.Context, token, hubURL, nodeID, fallbackHubURL string) error {
	_ = fallbackHubURL
	if err := validateToken(token); err != nil {
		return err
	}

	// Read current service definition. The ORIGINAL content is kept for a
	// best-effort restore if a post-write step fails (split-brain guard).
	content, err := os.ReadFile(serviceUnitPath)
	if err != nil {
		return fmt.Errorf("failed to read service unit: %w", err)
	}

	newContent, tokenReplaced, err := rewriteUnitTokenLines(string(content), token, hubURL, nodeID)
	if err != nil {
		return err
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
		if _, err := tmpFile.WriteString(newContent); err != nil {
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

	// Daemon reload. On failure, best-effort RESTORE the original unit so the
	// on-disk definition never diverges from the backend's rolled-back DB
	// state (split-brain, review note): the agent would otherwise come back up
	// later with a token the backend has already rolled back.
	if err := exec.CommandContext(ctx, "systemctl", "daemon-reload").Run(); err != nil {
		restoreUnitFile(content, originalMode)
		return fmt.Errorf("daemon-reload failed: %w", err)
	}

	// Schedule detached delayed restart via systemd-run
	if err := scheduleDelayedRestart(2 * time.Second); err != nil {
		restoreUnitFile(content, originalMode)
		return err
	}
	return nil
}

// rewriteUnitTokenLines rewrites every ExecStart line of a systemd unit with
// the new token/hub/node flags. Blank "ExecStart=" reset directives (systemd's
// idiom for clearing previous ExecStart entries before the real one) are
// preserved untouched — appending --token to them would create a garbage
// ExecStart with no executable and break the unit (review note).
func rewriteUnitTokenLines(content, token, hubURL, nodeID string) (string, bool, error) {
	lines := strings.Split(content, "\n")
	var newLines []string
	tokenReplaced := false

	for _, line := range lines {
		trimmed := strings.TrimSpace(line)
		if !strings.HasPrefix(trimmed, "ExecStart=") {
			newLines = append(newLines, line)
			continue
		}
		if strings.TrimSpace(strings.TrimPrefix(trimmed, "ExecStart=")) == "" {
			// Reset directive — keep as-is.
			newLines = append(newLines, line)
			continue
		}
		updatedLine, replaced, err := updateExecStart(line, token, hubURL, nodeID)
		if err != nil {
			return "", false, fmt.Errorf("failed to update ExecStart: %w", err)
		}
		newLines = append(newLines, updatedLine)
		tokenReplaced = tokenReplaced || replaced
	}

	return strings.Join(newLines, "\n"), tokenReplaced, nil
}

// restoreUnitFile best-effort writes the ORIGINAL unit content back after a
// post-write failure, keeping the on-disk config consistent with the
// backend's token rollback (review note). Errors are intentionally swallowed:
// the caller already has a more important failure to report.
func restoreUnitFile(content []byte, mode os.FileMode) {
	tmpFile, err := os.CreateTemp(filepath.Dir(serviceUnitPath), ".controlplane-agent-unit-*")
	if err != nil {
		return
	}
	tmpPath := tmpFile.Name()
	if _, err := tmpFile.Write(content); err != nil {
		_ = tmpFile.Close()
		_ = os.Remove(tmpPath)
		return
	}
	if err := tmpFile.Sync(); err != nil {
		_ = tmpFile.Close()
		_ = os.Remove(tmpPath)
		return
	}
	if err := tmpFile.Close(); err != nil {
		_ = os.Remove(tmpPath)
		return
	}
	_ = os.Chmod(tmpPath, mode)
	if err := os.Rename(tmpPath, serviceUnitPath); err != nil {
		_ = os.Remove(tmpPath)
		return
	}
	// Best effort: re-sync systemd with the restored file.
	_ = exec.Command("systemctl", "daemon-reload").Run()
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

	// Reap the child so it does not linger as a zombie handle (mirrors
	// enroll_windows.go). The systemd-run/setsid child outlives this call by
	// design; Wait() here only collects the exit status.
	child := cmd
	go func() { _ = child.Wait() }()

	// Don't wait - let it run detached (the script self-removes)
	return nil
}