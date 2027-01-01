package runner

import (
	"crypto/sha256"
	"encoding/hex"
	"errors"
	"fmt"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"time"
)

// DetachedScriptRequest describes a remediation script execution dispatched by
// the backend (START_DETACHED_COMMAND with script fields). The backend has
// already normalized line endings and computed the SHA-256 of the normalized
// bytes; the agent RE-verifies both before launch and fails closed on any
// mismatch (immutable-digest approval invariant).
type DetachedScriptRequest struct {
	JobID               string
	ScriptContent       string
	ExpectedSha256      string
	OsType              string // "windows" | "linux" (must match runtime.GOOS)
	Shell               string // "powershell"|"pwsh" (windows), "bash"|"sh" (linux)
	TimeoutSeconds      int
	SeparateStreams     bool
	CleanupScriptOnExit bool
	RunHostID           string
	HostID              string
	UploadLogURL        string
}

// scriptLaunch carries the resolved platform launch parameters for
// launchDetachedScript (implemented per-OS in detached_unix.go /
// detached_windows.go).
type scriptLaunch struct {
	ShellBin            string
	ScriptPath          string
	TimeoutSeconds      int
	SeparateStreams     bool
	CleanupScriptOnExit bool
}

// resolvedScriptTarget is the outcome of OS/shell validation.
type resolvedScriptTarget struct {
	shellBin   string
	scriptName string // script.ps1 | script.sh
}

// shellQuote POSIX-single-quotes s for safe embedding in /bin/sh wrappers
// (platform-neutral: also used by the Unix wrapper builders tested on any host).
func shellQuote(s string) string {
	return "'" + strings.ReplaceAll(s, "'", `'\''`) + "'"
}

// resolveScriptTarget validates the requested osType/shell pair against the
// agent's actual OS and FAILS CLOSED when they disagree or when the shell
// binary is not available on this host. There is deliberately no silent
// cross-shell fallback (the historical sh/bash -> powershell.exe rewrite was
// removed in favor of explicit errors).
func resolveScriptTarget(osType, shell string) (resolvedScriptTarget, error) {
	goos := runtime.GOOS // "linux" | "windows" (the only two supported agent targets)

	normalizedOS := strings.ToLower(strings.TrimSpace(osType))
	if normalizedOS == "" {
		normalizedOS = goos
	}
	if normalizedOS != goos {
		return resolvedScriptTarget{}, fmt.Errorf(
			"OS/shell mismatch: remediation run targets %q but this agent runs on %q", normalizedOS, goos)
	}

	normalizedShell := strings.ToLower(strings.TrimSpace(shell))
	var shellBin, scriptName string
	switch goos {
	case "windows":
		scriptName = "script.ps1"
		switch normalizedShell {
		case "powershell":
			shellBin = "powershell.exe"
		case "pwsh":
			shellBin = "pwsh.exe"
		default:
			return resolvedScriptTarget{}, fmt.Errorf(
				"OS/shell mismatch: shell %q is not valid on windows (use 'powershell' or 'pwsh')", shell)
		}
	default:
		scriptName = "script.sh"
		switch normalizedShell {
		case "bash":
			shellBin = "bash"
		case "sh":
			shellBin = "sh"
		default:
			return resolvedScriptTarget{}, fmt.Errorf(
				"OS/shell mismatch: shell %q is not valid on linux (use 'bash' or 'sh')", shell)
		}
	}

	if _, err := exec.LookPath(shellBin); err != nil {
		return resolvedScriptTarget{}, fmt.Errorf(
			"OS/shell mismatch: shell %q is not available on %s: %w", shellBin, goos, err)
	}

	return resolvedScriptTarget{shellBin: shellBin, scriptName: scriptName}, nil
}

// NormalizeScriptContent applies the canonical line-ending normalization shared
// by the backend (RemediationScriptNormalizer) and this agent: CRLF -> LF first,
// then LF -> CRLF when targeting Windows. Both sides MUST implement this
// identically or the SHA-256 verification fails closed.
func NormalizeScriptContent(content string, windowsTarget bool) string {
	normalized := strings.ReplaceAll(content, "\r\n", "\n")
	if windowsTarget {
		normalized = strings.ReplaceAll(normalized, "\n", "\r\n")
	}
	return normalized
}

// ComputeScriptSha256 returns the lowercase hex SHA-256 of the given content's
// UTF-8 bytes.
func ComputeScriptSha256(content string) string {
	sum := sha256.Sum256([]byte(content))
	return hex.EncodeToString(sum[:])
}

// StartScript launches a remediation script detached from the agent process,
// mirroring Start's durability guarantees (meta.json, pid file, exit_code,
// systemd-run/setsid on Unix; detached PowerShell on Windows) with script-
// specific additions:
//   - OS/shell validation + SHA-256 re-verification (fail closed),
//   - CRLF/LF normalization before writing jobDir/script.{ps1|sh} (0700),
//   - separate stdout.log / stderr.log (SeparateStreams) with 1-byte-buffered
//     real-time flushing,
//   - agent-side timeout watchdog (writes the 'timed_out' marker, exit 124),
//   - immediate script-file deletion on exit when CleanupScriptOnExit is set.
func (r *DetachedRunner) StartScript(req DetachedScriptRequest) DetachedResult {
	r.mu.Lock()
	defer r.mu.Unlock()

	fail := func(err error) DetachedResult {
		return DetachedResult{Accepted: false, State: "failed", Error: err.Error()}
	}

	sanitizedID, err := sanitizeJobID(req.JobID)
	if err != nil {
		return fail(err)
	}

	if strings.TrimSpace(req.ScriptContent) == "" {
		return fail(errors.New("script content is required"))
	}

	expected := strings.ToLower(strings.TrimSpace(req.ExpectedSha256))
	if len(expected) != 64 {
		return fail(errors.New("expectedSha256 (64-char lowercase hex SHA-256 of the normalized script) is required"))
	}

	target, err := resolveScriptTarget(req.OsType, req.Shell)
	if err != nil {
		return fail(err)
	}

	normalized := NormalizeScriptContent(req.ScriptContent, runtime.GOOS == "windows")
	actual := ComputeScriptSha256(normalized)
	if actual != expected {
		return fail(fmt.Errorf(
			"script SHA-256 mismatch: approved digest %s but the normalized script hashes to %s", expected, actual))
	}

	baseDir := r.baseDir()
	jobDir, err := resolveJobDir(baseDir, sanitizedID)
	if err != nil {
		return fail(err)
	}

	metaPath := filepath.Join(jobDir, "meta.json")
	if _, err := os.Stat(metaPath); err == nil {
		// Idempotent re-dispatch: report current state instead of spawning twice.
		res := r.pollUnlocked(req.JobID, 0, 0, nil)
		res.Accepted = true
		res.AlreadyStarted = true
		return res
	}

	if err := os.MkdirAll(jobDir, 0o700); err != nil {
		return fail(fmt.Errorf("failed to create job directory: %w", err))
	}

	scriptPath := filepath.Join(jobDir, target.scriptName)
	if err := os.WriteFile(scriptPath, []byte(normalized), 0o700); err != nil {
		_ = os.RemoveAll(jobDir)
		return fail(fmt.Errorf("failed to write %s: %w", target.scriptName, err))
	}

	// Pre-create the log files so concurrent polls always find them immediately.
	logNames := []string{"output.log"}
	if req.SeparateStreams {
		logNames = append(logNames, "stdout.log", "stderr.log")
	}
	for _, name := range logNames {
		if f, err := os.OpenFile(filepath.Join(jobDir, name), os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0o600); err == nil {
			_ = f.Close()
		}
	}

	pid, unitName, launcher, err := launchDetachedScript(jobDir, sanitizedID, scriptLaunch{
		ShellBin:            target.shellBin,
		ScriptPath:          scriptPath,
		TimeoutSeconds:      req.TimeoutSeconds,
		SeparateStreams:     req.SeparateStreams,
		CleanupScriptOnExit: req.CleanupScriptOnExit,
	})
	if err != nil {
		_ = os.RemoveAll(jobDir)
		return fail(err)
	}

	meta := DetachedJobMeta{
		JobID:               req.JobID,
		Command:             target.shellBin,
		Args:                []string{target.scriptName},
		StartedAt:           time.Now().UTC(),
		PID:                 pid,
		UnitName:            unitName,
		Launcher:            launcher,
		ScriptPath:          scriptPath,
		ScriptSha256:        expected,
		StdoutLog:           "stdout.log",
		StderrLog:           "stderr.log",
		SeparateStreams:     req.SeparateStreams,
		CleanupScriptOnExit: req.CleanupScriptOnExit,
		TimeoutSeconds:      req.TimeoutSeconds,
		RunHostID:           req.RunHostID,
		HostID:              req.HostID,
		UploadLogURL:        req.UploadLogURL,
	}

	if err := writeMetaAtomic(metaPath, &meta); err != nil {
		return fail(fmt.Errorf("failed to write meta.json: %w", err))
	}

	return DetachedResult{
		Accepted:       true,
		AlreadyStarted: false,
		State:          "running",
		NextLogOffset:  0,
	}
}

// buildUnixScriptWrapperScript renders the /bin/sh wrapper used by
// launchDetachedScript on Unix. Kept platform-neutral (no build tags) so it is
// unit-testable on every host via go test ./...
//
// Contract:
//   - writes the wrapper PID atomically to jobDir/pid,
//   - launches the script with the resolved shell, appending stdout/stderr to
//     stdout.log + stderr.log (separate) or output.log (merged legacy layout),
//   - optional timeout watchdog: after TimeoutSeconds it writes the 'timed_out'
//     marker and SIGTERMs the ENTIRE process group (the wrapper is the group
//     leader under setsid/systemd-run, so -$$ reaches script + grandchildren),
//   - TERM/INT/HUP trap writes exit_code (124 when the timed_out marker is
//     present, else 130) and (optionally) removes the script file, so an
//     operator cancel or watchdog kill converges cleanly instead of leaving
//     'exited unexpectedly without writing exit_code',
//   - after wait: 'timed_out' marker forces exit 124, 'cancelled' marker forces
//     exit 130, exit_code is written atomically, and the script file is removed
//     immediately when cleanup is enabled.
//
// Note: dash (Debian/Ubuntu /bin/sh) rejects `kill -- -N` and quoted "-N"
// forms, and job control (set -m) is unavailable without a tty — the unquoted
// `kill -TERM -$$` group form is the portable one and is what both the
// watchdog and (externally) DetachedRunner.Cancel use.
func buildUnixScriptWrapperScript(jobDir, shellBin, scriptPath string, timeoutSeconds int, separateStreams, cleanupScript bool) string {
	var b strings.Builder
	b.WriteString("#!/bin/sh\n")
	b.WriteString("JOB_DIR=" + shellQuote(jobDir) + "\n")
	b.WriteString("SCRIPT_PATH=" + shellQuote(scriptPath) + "\n")

	// Signal trap: the trap body must not contain single quotes (it is embedded
	// inside trap '...'); variables expand at fire time. A signal means the job
	// was killed by the watchdog (timed_out marker -> 124) or the operator
	// (cancelled marker -> 130); default to 130.
	trapBody := `if [ -f "$JOB_DIR/timed_out" ]; then EC=124; else EC=130; fi`
	trapBody += `; echo $EC > "$JOB_DIR/exit_code.tmp" 2>/dev/null && mv -f "$JOB_DIR/exit_code.tmp" "$JOB_DIR/exit_code" 2>/dev/null`
	if cleanupScript {
		trapBody += `; rm -f "$SCRIPT_PATH" 2>/dev/null`
	}
	trapBody += "; exit $EC"
	b.WriteString("trap '" + trapBody + "' TERM INT HUP\n")

	b.WriteString("printf '%s\\n' \"$$\" > \"$JOB_DIR/pid.tmp\" && mv -f \"$JOB_DIR/pid.tmp\" \"$JOB_DIR/pid\"\n")

	launch := shellQuote(shellBin) + " " + shellQuote(scriptPath)
	if separateStreams {
		b.WriteString(launch + " >> \"$JOB_DIR/stdout.log\" 2>> \"$JOB_DIR/stderr.log\" &\n")
	} else {
		b.WriteString(launch + " >> \"$JOB_DIR/output.log\" 2>&1 &\n")
	}
	b.WriteString("CHILD=$!\n")

	if timeoutSeconds > 0 {
		b.WriteString("WATCHDOG=\n")
		b.WriteString(fmt.Sprintf("if [ %d -gt 0 ]; then\n", timeoutSeconds))
		b.WriteString("(\n")
		b.WriteString(fmt.Sprintf("  sleep %d\n", timeoutSeconds))
		b.WriteString("  if kill -0 \"$CHILD\" 2>/dev/null; then\n")
		b.WriteString("    echo timed_out > \"$JOB_DIR/timed_out.tmp\" && mv -f \"$JOB_DIR/timed_out.tmp\" \"$JOB_DIR/timed_out\"\n")
		// Kill the whole process group (wrapper is the group leader): the script,
		// its children, and this watchdog all die; the wrapper's trap records 124.
		b.WriteString("    kill -TERM -$$\n")
		b.WriteString("  fi\n")
		b.WriteString(") &\n")
		b.WriteString("WATCHDOG=$!\n")
		b.WriteString("fi\n")
	} else {
		b.WriteString("WATCHDOG=\n")
	}

	b.WriteString("wait \"$CHILD\"\n")
	b.WriteString("EC=$?\n")
	b.WriteString("if [ -n \"$WATCHDOG\" ]; then kill \"$WATCHDOG\" 2>/dev/null; fi\n")
	b.WriteString("if [ -f \"$JOB_DIR/timed_out\" ]; then EC=124; fi\n")
	b.WriteString("if [ -f \"$JOB_DIR/cancelled\" ]; then EC=130; fi\n")
	b.WriteString("printf '%s\\n' \"$EC\" > \"$JOB_DIR/exit_code.tmp\" && mv -f \"$JOB_DIR/exit_code.tmp\" \"$JOB_DIR/exit_code\"\n")
	if cleanupScript {
		b.WriteString("rm -f \"$SCRIPT_PATH\"\n")
	}
	b.WriteString("exit \"$EC\"\n")
	return b.String()
}
