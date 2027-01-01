package runner

import (
	"context"
	"strings"
	"testing"
	"time"
)

func TestProcessRunner_ExecuteCommand(t *testing.T) {
	runner := NewProcessRunner()

	var frames []Frame
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	err := runner.ExecuteCommand(ctx, "job-123", "echo", []string{"hello", "world"}, func(f Frame) {
		frames = append(frames, f)
	})

	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}

	if len(frames) < 3 {
		t.Fatalf("expected at least 3 frames (system start, stdout, system complete), got %d", len(frames))
	}

	// Verify monotonic sequence IDs
	for i := 1; i < len(frames); i++ {
		if frames[i].SequenceID <= frames[i-1].SequenceID {
			t.Errorf("expected sequenceId to be strictly monotonic: frame[%d]=%d, frame[%d]=%d",
				i-1, frames[i-1].SequenceID, i, frames[i].SequenceID)
		}
	}

	// Check stdout line
	foundStdout := false
	for _, f := range frames {
		if f.StreamType == "stdout" && f.LogLine == "hello world" {
			foundStdout = true
			break
		}
	}

	if !foundStdout {
		t.Errorf("did not find expected stdout frame 'hello world'")
	}
}

// TestProcessRunner_FailsClosedOnUnavailableCommand guards the removal of the
// silent sh/bash -> powershell.exe rewrite: a command that is not available on
// this OS must produce an explicit OS/shell mismatch error (plus a system error
// frame the backend frames as a failure), never a silent cross-shell execution.
func TestProcessRunner_FailsClosedOnUnavailableCommand(t *testing.T) {
	runner := NewProcessRunner()

	var frames []Frame
	err := runner.ExecuteCommand(context.Background(), "job-missing-cmd", "controlplane-definitely-not-a-real-command", nil, func(f Frame) {
		frames = append(frames, f)
	})

	if err == nil {
		t.Fatal("expected an error for an unavailable command, got nil")
	}
	if !strings.Contains(err.Error(), "OS/shell mismatch") {
		t.Errorf("expected OS/shell mismatch error, got %q", err.Error())
	}

	foundErrorFrame := false
	for _, f := range frames {
		if f.StreamType == "system" && strings.Contains(f.LogLine, "OS/shell mismatch") {
			foundErrorFrame = true
			break
		}
	}
	if !foundErrorFrame {
		t.Errorf("expected a system error frame with the mismatch detail, got %+v", frames)
	}
}

func TestResolveShellInvocation(t *testing.T) {
	// On Linux (CI), powershell falls back to pwsh-if-present else /bin/sh;
	// cmd falls back to /bin/sh; sh/bash map to real shells.
	cmd, args := resolveShellInvocation("sh", "echo hi", []string{"there"})
	if cmd != "/bin/sh" || len(args) != 2 || args[0] != "-c" || args[1] != "echo hi there" {
		t.Fatalf("sh mapping = %q %v", cmd, args)
	}

	cmd, args = resolveShellInvocation("cmd", "dir", nil)
	if cmd != "/bin/sh" || args[1] != "dir" {
		t.Fatalf("cmd fallback mapping = %q %v", cmd, args)
	}

	cmd, args = resolveShellInvocation("powershell", "Get-Process", nil)
	if args[len(args)-1] != "Get-Process" {
		t.Fatalf("powershell mapping missing script: %q %v", cmd, args)
	}

	// Unknown shells fall back to direct execution (review #7 hardening).
	cmd, args = resolveShellInvocation("nonsense-shell", "echo", []string{"x"})
	if cmd != "echo" || len(args) != 1 || args[0] != "x" {
		t.Fatalf("unknown shell should be direct: %q %v", cmd, args)
	}
}

func TestExecuteCommandWithShell_CaseInsensitiveShell(t *testing.T) {
	r := NewProcessRunner()
	var frames []Frame
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	// Uppercase shell value must still resolve (backend normalization is
	// best-effort; older backends may forward mixed case).
	err := r.ExecuteCommandWithShell(ctx, "job-case", "SH", "echo", []string{"case-ok"}, func(f Frame) {
		frames = append(frames, f)
	})
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}
	found := false
	for _, f := range frames {
		if f.StreamType == "stdout" && f.LogLine == "case-ok" {
			found = true
		}
	}
	if !found {
		t.Fatalf("expected stdout 'case-ok', frames: %+v", frames)
	}
}

func TestRedactSensitiveData_EqualsFormTokenFlag(t *testing.T) {
	// The equals form ('--token=<value>') was not matched by tokenFlagPattern,
	// leaking non-cpat_ (legacy) token values echoed in command lines. The
	// cpat_ shape is caught by tokenPattern regardless.
	got := redactSensitiveData("agent install --token=legacy-secret-value --insecure")
	if strings.Contains(got, "legacy-secret-value") {
		t.Fatalf("equals-form token value leaked: %q", got)
	}
	if !strings.Contains(got, "--token [REDACTED]") {
		t.Fatalf("equals-form token flag not redacted: %q", got)
	}
	if !strings.Contains(got, "--insecure") {
		t.Fatalf("--insecure dropped: %q", got)
	}

	// Space form still redacted, and a bare '--token' with no value is left alone.
	got2 := redactSensitiveData("agent install --token legacy-space-value")
	if strings.Contains(got2, "legacy-space-value") {
		t.Fatalf("space-form token value leaked: %q", got2)
	}
}

func TestExecuteCommandWithShell_RedactsTokensInFrames(t *testing.T) {
	r := NewProcessRunner()
	var frames []Frame
	ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
	defer cancel()

	secret := "cpat_secretvalue123456"
	err := r.ExecuteCommandWithShell(ctx, "job-redact", "sh", "echo", []string{secret}, func(f Frame) {
		frames = append(frames, f)
	})
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}
	for _, f := range frames {
		if strings.Contains(f.LogLine, secret) {
			t.Fatalf("raw token leaked in frame: %q", f.LogLine)
		}
	}
}
