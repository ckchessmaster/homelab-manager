//go:build !windows

package runner

import (
	"context"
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

func shellQuote(s string) string {
	return "'" + strings.ReplaceAll(s, "'", `'\''`) + "'"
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
