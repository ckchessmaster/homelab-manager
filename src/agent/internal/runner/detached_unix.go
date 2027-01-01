//go:build !windows

package runner

import (
	"context"
	"errors"
	"fmt"
	"log"
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"syscall"
	"time"
)

func defaultDetachedBaseDir() string {
	const linuxDefault = "/var/lib/controlplane-agent/jobs"
	if ensureWritableDir(linuxDefault) {
		return linuxDefault
	}
	fallback := filepath.Join(os.TempDir(), "controlplane-agent-jobs")
	_ = os.MkdirAll(fallback, 0o700)
	return fallback
}

func buildUnixWrapperScript(jobDir, command string, args []string) string {
	parts := make([]string, 0, 1+len(args))
	parts = append(parts, shellQuote(command))
	for _, a := range args {
		parts = append(parts, shellQuote(a))
	}
	cmdLine := strings.Join(parts, " ")

	var b strings.Builder
	b.WriteString("#!/bin/sh\n")
	b.WriteString("JOB_DIR=")
	b.WriteString(shellQuote(jobDir))
	b.WriteString("\n")
	b.WriteString("printf '%s\\n' \"$$\" > \"$JOB_DIR/pid.tmp\" && mv -f \"$JOB_DIR/pid.tmp\" \"$JOB_DIR/pid\"\n")
	b.WriteString(cmdLine)
	b.WriteString(" >> \"$JOB_DIR/output.log\" 2>&1\n")
	b.WriteString("EC=$?\n")
	b.WriteString("printf '%s\\n' \"$EC\" > \"$JOB_DIR/exit_code.tmp\" && mv -f \"$JOB_DIR/exit_code.tmp\" \"$JOB_DIR/exit_code\"\n")
	b.WriteString("exit \"$EC\"\n")
	return b.String()
}

func launchDetached(jobDir, sanitizedID, command string, args []string) (int, string, string, error) {
	runScriptPath := filepath.Join(jobDir, "run.sh")
	script := buildUnixWrapperScript(jobDir, command, args)
	if err := os.WriteFile(runScriptPath, []byte(script), 0o700); err != nil {
		return 0, "", "", fmt.Errorf("failed to write run.sh: %w", err)
	}

	// Prefer systemd-run when running on a real systemd host so the job lives in its own
	// transient scope/service unit and survives controlplane-agent.service restarts.
	if _, pathErr := exec.LookPath("systemd-run"); pathErr == nil {
		if info, statErr := os.Stat("/run/systemd/system"); statErr == nil && info.IsDir() {
			prefix := sanitizedID
			if len(prefix) > 12 {
				prefix = prefix[:12]
			}
			unitName := "cp-job-" + prefix

			ctx, cancel := context.WithTimeout(context.Background(), 15*time.Second)
			cmd := exec.CommandContext(
				ctx,
				"systemd-run",
				"--unit="+unitName,
				"--collect",
				"--service-type=exec",
				"--property=KillMode=process",
				"--quiet",
				"/bin/sh",
				runScriptPath,
			)
			out, runErr := cmd.CombinedOutput()
			cancel()
			if runErr == nil {
				pid := readPIDFile(filepath.Join(jobDir, "pid"))
				return pid, unitName, "systemd-run", nil
			}
			log.Printf("[Agent] systemd-run failed for job %s (%v: %s); falling back to setsid", sanitizedID, runErr, strings.TrimSpace(string(out)))
		}
	}

	cmd := exec.Command("/bin/sh", runScriptPath)
	cmd.Stdin = nil
	cmd.Stdout = nil
	cmd.Stderr = nil
	cmd.SysProcAttr = &syscall.SysProcAttr{
		Setsid: true,
	}

	if err := cmd.Start(); err != nil {
		return 0, "", "", fmt.Errorf("failed to start detached process via setsid: %w", err)
	}

	pid := cmd.Process.Pid
	go func() {
		_ = cmd.Wait()
	}()

	return pid, "", "setsid", nil
}

// launchDetachedScript starts a remediation script detached from the agent
// process (mirrors launchDetached, with script-specific wrapper semantics:
// separate stdout/stderr logs, timeout watchdog, immediate script cleanup,
// and a TERM trap that converges operator cancels to exit 130).
func launchDetachedScript(jobDir, sanitizedID string, launch scriptLaunch) (int, string, string, error) {
	runScriptPath := filepath.Join(jobDir, "run.sh")
	script := buildUnixScriptWrapperScript(
		jobDir, launch.ShellBin, launch.ScriptPath,
		launch.TimeoutSeconds, launch.SeparateStreams, launch.CleanupScriptOnExit)
	if err := os.WriteFile(runScriptPath, []byte(script), 0o700); err != nil {
		return 0, "", "", fmt.Errorf("failed to write run.sh: %w", err)
	}

	// Prefer systemd-run on real systemd hosts so the job lives in its own
	// transient unit and survives controlplane-agent.service restarts. Script
	// units deliberately use KillMode=control-group (NOT the legacy jobs'
	// KillMode=process): `systemctl stop` from DetachedRunner.Cancel must
	// terminate the ENTIRE process tree (script + children), not just the
	// wrapper shell.
	if _, pathErr := exec.LookPath("systemd-run"); pathErr == nil {
		if info, statErr := os.Stat("/run/systemd/system"); statErr == nil && info.IsDir() {
			prefix := sanitizedID
			if len(prefix) > 12 {
				prefix = prefix[:12]
			}
			unitName := "cp-job-" + prefix

			ctx, cancel := context.WithTimeout(context.Background(), 15*time.Second)
			cmd := exec.CommandContext(
				ctx,
				"systemd-run",
				"--unit="+unitName,
				"--collect",
				"--service-type=exec",
				"--property=KillMode=control-group",
				"--quiet",
				"/bin/sh",
				runScriptPath,
			)
			out, runErr := cmd.CombinedOutput()
			cancel()
			if runErr == nil {
				pid := readPIDFile(filepath.Join(jobDir, "pid"))
				return pid, unitName, "systemd-run", nil
			}
			log.Printf("[Agent] systemd-run failed for script job %s (%v: %s); falling back to setsid", sanitizedID, runErr, strings.TrimSpace(string(out)))
		}
	}

	cmd := exec.Command("/bin/sh", runScriptPath)
	cmd.Stdin = nil
	cmd.Stdout = nil
	cmd.Stderr = nil
	cmd.SysProcAttr = &syscall.SysProcAttr{
		Setsid: true,
	}

	if err := cmd.Start(); err != nil {
		return 0, "", "", fmt.Errorf("failed to start detached script process via setsid: %w", err)
	}

	pid := cmd.Process.Pid
	go func() {
		_ = cmd.Wait()
	}()

	return pid, "", "setsid", nil
}

// killDetachedTree terminates a detached script's process tree (operator
// CANCEL_COMMAND): `systemctl stop <unit>` for systemd-run jobs (KillMode=
// control-group kills the whole cgroup), otherwise a negative-PGID SIGTERM
// with a 5s grace period followed by SIGKILL (the setsid launcher makes the
// wrapper the process-group leader, so -pid reaches script + watchdog).
func killDetachedTree(pid int, unitName string) (bool, error) {
	if unitName != "" {
		ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
		err := exec.CommandContext(ctx, "systemctl", "stop", unitName).Run()
		cancel()
		if err == nil {
			return true, nil
		}
		// The unit may already be inactive/gone; fall through to signals.
		log.Printf("[Agent] systemctl stop %s failed (%v); falling back to process-group signals", unitName, err)
	}

	if pid <= 0 {
		return false, nil
	}

	termErr := syscall.Kill(-pid, syscall.SIGTERM)
	if termErr != nil {
		directErr := syscall.Kill(pid, syscall.SIGTERM)
		if directErr != nil {
			if errors.Is(directErr, syscall.ESRCH) {
				// Process already gone: cancellation succeeded vacuously.
				return true, nil
			}
			return false, directErr
		}
	}

	deadline := time.Now().Add(5 * time.Second)
	for time.Now().Before(deadline) {
		if !isProcessAlive(pid) && syscall.Kill(-pid, 0) != nil {
			break
		}
		time.Sleep(200 * time.Millisecond)
	}

	_ = syscall.Kill(-pid, syscall.SIGKILL)
	_ = syscall.Kill(pid, syscall.SIGKILL)
	return true, nil
}

func isSystemdUnitActive(unitName string) bool {
	if unitName == "" {
		return false
	}
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	out, err := exec.CommandContext(ctx, "systemctl", "is-active", unitName).Output()
	if err == nil {
		return true
	}
	state := strings.TrimSpace(string(out))
	return state == "active" || state == "activating" || state == "reloading"
}

func isProcessAlive(pid int) bool {
	if pid <= 0 {
		return false
	}

	// On Linux, detect zombie processes so an unreaped exited process is not treated as running.
	if data, err := os.ReadFile(fmt.Sprintf("/proc/%d/stat", pid)); err == nil {
		s := string(data)
		if idx := strings.LastIndexByte(s, ')'); idx >= 0 && idx+2 < len(s) {
			procState := s[idx+2]
			if procState == 'Z' || procState == 'X' {
				return false
			}
		}
	}

	err := syscall.Kill(pid, 0)
	return err == nil || err == syscall.EPERM
}
