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
