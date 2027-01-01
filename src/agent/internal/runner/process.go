package runner

import (
	"bufio"
	"context"
	"fmt"
	"io"
	"os/exec"
	"regexp"
	"runtime"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

type ProcessRunner struct{}

func NewProcessRunner() *ProcessRunner {
	return &ProcessRunner{}
}

// redactTokens removes any cpat_ tokens or --token arguments from log output.
// The flag pattern covers BOTH the space ('--token x') and equals
// ('--token=x') forms so legacy (non-cpat_) token values echoed in command
// lines are redacted too.
var tokenPattern = regexp.MustCompile(`cpat_[A-Za-z0-9_-]{10,}`)
var tokenFlagPattern = regexp.MustCompile(`--token(?:\s+|=)\S*`)

func redactSensitiveData(text string) string {
	text = tokenPattern.ReplaceAllString(text, "[REDACTED_TOKEN]")
	text = tokenFlagPattern.ReplaceAllString(text, "--token [REDACTED]")
	return text
}

// RedactSensitiveData exposes the cpat_ token / --token argument redaction for
// callers (e.g. the agent's command dispatch logging) that must never log raw
// secrets.
func RedactSensitiveData(text string) string {
	return redactSensitiveData(text)
}

func (r *ProcessRunner) ExecuteCommand(
	ctx context.Context,
	jobID string,
	command string,
	args []string,
	onFrame func(Frame),
) error {
	return r.ExecuteCommandWithShell(ctx, jobID, "", command, args, onFrame)
}

func (r *ProcessRunner) ExecuteCommandWithShell(
	ctx context.Context,
	jobID string,
	shell string,
	command string,
	args []string,
	onFrame func(Frame),
) error {
	var seq int64

	emitFrame := func(streamType, line string) {
		currentSeq := atomic.AddInt64(&seq, 1)
		// Redact sensitive tokens from log output
		line = redactSensitiveData(line)
		onFrame(Frame{
			JobID:      jobID,
			SequenceID: currentSeq,
			StreamType: streamType,
			LogLine:    line,
			Timestamp:  time.Now().UTC(),
		})
	}

	// Handle shell selection (case-insensitive: older backends may forward
	// un-lowercased values; the allowlist switch below is case-sensitive).
	shell = strings.ToLower(strings.TrimSpace(shell))
	if shell != "" && shell != "direct" {
		command, args = resolveShellInvocation(shell, command, args)
	} else {
		// Fail closed on OS/shell mismatch: never silently rewrite a POSIX shell
		// command (sh/bash) to powershell.exe on Windows (the legacy auto-wrap
		// is removed). Cross-shell execution is a safety hazard for remediation
		// workflows — if the requested command is not available on this OS,
		// report an explicit error instead of running something else under the
		// caller's identity. All backend callers branch explicitly on OS.
		if _, err := exec.LookPath(command); err != nil {
			emitFrame("system", fmt.Sprintf("Process error: OS/shell mismatch: command %q is not available on %s (%v)", command, runtime.GOOS, err))
			return fmt.Errorf("OS/shell mismatch: command %q is not available on %s: %w", command, runtime.GOOS, err)
		}
	}

	// Redact command and args before logging
	displayCmd := command
	displayArgs := args
	if len(displayArgs) > 0 {
		displayCmd = fmt.Sprintf("%s %v", command, displayArgs)
	}
	displayCmd = redactSensitiveData(displayCmd)
	emitFrame("system", fmt.Sprintf("Starting execution: %s", displayCmd))

	cmd := exec.CommandContext(ctx, command, args...)

	stdoutPipe, err := cmd.StdoutPipe()
	if err != nil {
		emitFrame("system", fmt.Sprintf("Failed to acquire stdout pipe: %v", err))
		return err
	}

	stderrPipe, err := cmd.StderrPipe()
	if err != nil {
		emitFrame("system", fmt.Sprintf("Failed to acquire stderr pipe: %v", err))
		return err
	}

	if err := cmd.Start(); err != nil {
		emitFrame("system", fmt.Sprintf("Failed to start process: %v", err))
		return err
	}

	var wg sync.WaitGroup
	wg.Add(2)

	// Stream stdout
	go func() {
		defer wg.Done()
		streamLines(stdoutPipe, func(line string) {
			emitFrame("stdout", line)
		})
	}()

	// Stream stderr
	go func() {
		defer wg.Done()
		streamLines(stderrPipe, func(line string) {
			emitFrame("stderr", line)
		})
	}()

	// Wait for pipe readers to finish
	wg.Wait()

	// Wait for process termination
	waitErr := cmd.Wait()
	if waitErr != nil {
		if exitErr, ok := waitErr.(*exec.ExitError); ok {
			emitFrame("system", fmt.Sprintf("Process exited with code %d", exitErr.ExitCode()))
			return waitErr
		}
		emitFrame("system", fmt.Sprintf("Process error: %v", waitErr))
		return waitErr
	}

	emitFrame("system", "Process completed successfully (exit code 0)")
	return nil
}

func streamLines(r io.Reader, onLine func(string)) {
	scanner := bufio.NewScanner(r)
	buf := make([]byte, 64*1024)
	scanner.Buffer(buf, 1024*1024)
	for scanner.Scan() {
		onLine(scanner.Text())
	}
}

func resolveShellInvocation(shell, command string, args []string) (string, []string) {
	// Build full command line for shell execution
	fullLine := command
	if len(args) > 0 {
		fullLine = command + " " + strings.Join(args, " ")
	}

	switch shell {
	case "powershell":
		if runtime.GOOS == "windows" {
			return "powershell.exe", []string{"-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", fullLine}
		}
		// Fallback to pwsh on non-Windows if available
		if _, err := exec.LookPath("pwsh"); err == nil {
			return "pwsh", []string{"-NoProfile", "-NonInteractive", "-Command", fullLine}
		}
		// Final fallback to sh
		return "/bin/sh", []string{"-c", fullLine}

	case "cmd":
		if runtime.GOOS == "windows" {
			return "cmd.exe", []string{"/c", fullLine}
		}
		// Fallback to sh on non-Windows
		return "/bin/sh", []string{"-c", fullLine}

	case "sh":
		return "/bin/sh", []string{"-c", fullLine}

	case "bash":
		// Try bash first, fallback to sh
		if _, err := exec.LookPath("bash"); err == nil {
			return "bash", []string{"-c", fullLine}
		}
		return "/bin/sh", []string{"-c", fullLine}

	default:
		// Unknown shell, use direct execution
		return command, args
	}
}
