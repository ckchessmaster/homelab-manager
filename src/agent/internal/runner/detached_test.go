package runner

import (
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
	"time"
)

func shellCommand(unixScript, winScript string) (string, []string) {
	if runtime.GOOS == "windows" {
		return "powershell.exe", []string{"-NoProfile", "-NonInteractive", "-Command", winScript}
	}
	return "sh", []string{"-c", unixScript}
}

func waitForDetachedDone(t *testing.T, r *DetachedRunner, jobID string, timeout time.Duration) (DetachedResult, []string) {
	t.Helper()
	deadline := time.Now().Add(timeout)
	var (
		offset   int64
		allLines []string
		last     DetachedResult
	)
	for time.Now().Before(deadline) {
		res := r.Poll(jobID, offset, 0)
		last = res
		if len(res.Lines) > 0 {
			allLines = append(allLines, res.Lines...)
		}
		offset = res.NextLogOffset
		if res.State == "completed" || res.State == "failed" {
			// Drain any remaining log chunks if output exceeded maxBytes
			for {
				more := r.Poll(jobID, offset, 0)
				if len(more.Lines) > 0 {
					allLines = append(allLines, more.Lines...)
				}
				if more.NextLogOffset == offset {
					break
				}
				offset = more.NextLogOffset
			}
			return last, allLines
		}
		time.Sleep(50 * time.Millisecond)
	}
	t.Fatalf("timed out waiting for detached job %q; last result: %+v", jobID, last)
	return last, allLines
}

func TestDetachedRunner_StartAndPollSuccess(t *testing.T) {
	r := NewDetachedRunnerWithDir(t.TempDir())

	cmd, args := shellCommand(
		"echo \"line one with 'quotes'\"\necho 'line two to stderr' >&2\nprintf 'final line without newline'",
		"Write-Output \"line one with 'quotes'\"; [Console]::Error.WriteLine('line two to stderr'); [Console]::Write('final line without newline')",
	)

	startRes := r.Start("job-success-001", cmd, args)
	if !startRes.Accepted || startRes.AlreadyStarted || startRes.State != "running" {
		t.Fatalf("unexpected start result: %+v", startRes)
	}

	finalRes, lines := waitForDetachedDone(t, r, "job-success-001", 10*time.Second)
	if finalRes.State != "completed" {
		t.Fatalf("expected state=completed, got %q (error=%q)", finalRes.State, finalRes.Error)
	}
	if finalRes.ExitCode == nil || *finalRes.ExitCode != 0 {
		t.Fatalf("expected exitCode=0, got %v", finalRes.ExitCode)
	}

	joined := strings.Join(lines, "\n")
	for _, want := range []string{"line one with 'quotes'", "line two to stderr", "final line without newline"} {
		if !strings.Contains(joined, want) {
			t.Errorf("expected output to contain %q, got:\n%s", want, joined)
		}
	}
}

func TestDetachedRunner_NonZeroExitCode(t *testing.T) {
	r := NewDetachedRunnerWithDir(t.TempDir())

	cmd, args := shellCommand(
		"echo 'about to fail'; exit 42",
		"Write-Output 'about to fail'; exit 42",
	)

	startRes := r.Start("job-fail-42", cmd, args)
	if !startRes.Accepted {
		t.Fatalf("expected start accepted, got %+v", startRes)
	}

	finalRes, lines := waitForDetachedDone(t, r, "job-fail-42", 10*time.Second)
	if finalRes.State != "failed" {
		t.Fatalf("expected state=failed, got %q", finalRes.State)
	}
	if finalRes.ExitCode == nil || *finalRes.ExitCode != 42 {
		t.Fatalf("expected exitCode=42, got %v", finalRes.ExitCode)
	}
	if !strings.Contains(strings.Join(lines, "\n"), "about to fail") {
		t.Errorf("expected output line 'about to fail', got %v", lines)
	}
}

func TestDetachedRunner_IdempotentStart(t *testing.T) {
	baseDir := t.TempDir()
	r := NewDetachedRunnerWithDir(baseDir)

	markerFile := filepath.Join(baseDir, "runs.txt")
	cmd, args := shellCommand(
		"echo run >> "+shellQuoteForTest(markerFile)+"; sleep 0.2",
		"Add-Content -Path '"+strings.ReplaceAll(markerFile, "'", "''")+"' -Value 'run'; Start-Sleep -Milliseconds 200",
	)

	first := r.Start("job-idempotent-1", cmd, args)
	if !first.Accepted || first.AlreadyStarted {
		t.Fatalf("expected first start accepted and not alreadyStarted, got %+v", first)
	}

	second := r.Start("job-idempotent-1", cmd, args)
	if !second.Accepted || !second.AlreadyStarted {
		t.Fatalf("expected second start accepted=true and alreadyStarted=true, got %+v", second)
	}

	finalRes, _ := waitForDetachedDone(t, r, "job-idempotent-1", 10*time.Second)
	if finalRes.State != "completed" || finalRes.ExitCode == nil || *finalRes.ExitCode != 0 {
		t.Fatalf("unexpected final state: %+v", finalRes)
	}

	// Third start after completion should also return AlreadyStarted with completed state and exitCode 0
	third := r.Start("job-idempotent-1", cmd, args)
	if !third.Accepted || !third.AlreadyStarted || third.State != "completed" || third.ExitCode == nil || *third.ExitCode != 0 {
		t.Fatalf("expected third start to report completed with exitCode=0, got %+v", third)
	}

	data, err := os.ReadFile(markerFile)
	if err != nil {
		t.Fatalf("failed reading marker file: %v", err)
	}
	runs := strings.Fields(string(data))
	if len(runs) != 1 {
		t.Fatalf("expected command to run exactly once, but marker had %d entries: %q", len(runs), string(data))
	}
}

func TestDetachedRunner_PollNotFound(t *testing.T) {
	r := NewDetachedRunnerWithDir(t.TempDir())
	res := r.Poll("non-existent-job", 0, 0)
	if res.State != "not_found" {
		t.Fatalf("expected state=not_found, got %+v", res)
	}
}

func TestDetachedRunner_SanitizeJobID(t *testing.T) {
	if _, err := sanitizeJobID(""); err == nil {
		t.Errorf("expected empty jobId to fail")
	}
	if _, err := sanitizeJobID("../../../.."); err == nil {
		t.Errorf("expected pure traversal jobId to fail")
	}

	baseDir := t.TempDir()
	sanitized, err := sanitizeJobID("../../etc/passwd")
	if err != nil {
		t.Fatalf("unexpected error sanitizing mixed jobId: %v", err)
	}
	if strings.ContainsAny(sanitized, `/\.`) {
		t.Errorf("sanitized jobId still contains path characters: %q", sanitized)
	}
	jobDir, err := resolveJobDir(baseDir, sanitized)
	if err != nil {
		t.Fatalf("resolveJobDir failed: %v", err)
	}
	if filepath.Dir(jobDir) != filepath.Clean(baseDir) {
		t.Errorf("jobDir %q escaped baseDir %q", jobDir, baseDir)
	}
}

func TestDetachedRunner_ReadLogLinesPartialAndChunked(t *testing.T) {
	logPath := filepath.Join(t.TempDir(), "output.log")
	content := "alpha\nbeta\ngamma-partial"
	if err := os.WriteFile(logPath, []byte(content), 0o600); err != nil {
		t.Fatal(err)
	}

	// While running, partial trailing line must NOT be returned or consumed.
	lines, nextOffset := readLogLines(logPath, 0, 32768, false)
	if len(lines) != 2 || lines[0] != "alpha" || lines[1] != "beta" {
		t.Fatalf("unexpected running lines: %v", lines)
	}
	wantOffset := int64(len("alpha\nbeta\n"))
	if nextOffset != wantOffset {
		t.Fatalf("expected nextOffset=%d, got %d", wantOffset, nextOffset)
	}

	// Polling again while still running returns no new lines and same offset.
	lines2, nextOffset2 := readLogLines(logPath, nextOffset, 32768, false)
	if len(lines2) != 0 || nextOffset2 != nextOffset {
		t.Fatalf("expected no lines while partial remains running, got lines=%v offset=%d", lines2, nextOffset2)
	}

	// Once finished, trailing partial line is flushed to EOF.
	lines3, nextOffset3 := readLogLines(logPath, nextOffset, 32768, true)
	if len(lines3) != 1 || lines3[0] != "gamma-partial" {
		t.Fatalf("expected trailing partial line on finish, got %v", lines3)
	}
	if nextOffset3 != int64(len(content)) {
		t.Fatalf("expected EOF offset %d, got %d", len(content), nextOffset3)
	}
}

func TestDetachedRunner_DeadProcessWithoutExitCode(t *testing.T) {
	baseDir := t.TempDir()
	r := NewDetachedRunnerWithDir(baseDir)

	jobDir := filepath.Join(baseDir, "job-orphan-1")
	if err := os.MkdirAll(jobDir, 0o700); err != nil {
		t.Fatal(err)
	}
	// Use a PID that is guaranteed not to exist (max int32-ish / 99999999)
	meta := &DetachedJobMeta{
		JobID:     "job-orphan-1",
		Command:   "sleep",
		Args:      []string{"10"},
		StartedAt: time.Now().UTC().Add(-time.Minute),
		PID:       99999999,
		Launcher:  "setsid",
	}
	if err := writeMetaAtomic(filepath.Join(jobDir, "meta.json"), meta); err != nil {
		t.Fatal(err)
	}

	res := r.Poll("job-orphan-1", 0, 0)
	if res.State != "failed" {
		t.Fatalf("expected state=failed for dead process without exit_code, got %+v", res)
	}
	if !strings.Contains(res.Error, "exit_code") {
		t.Errorf("expected error mentioning exit_code, got %q", res.Error)
	}
}

func TestDetachedRunner_CleanupOldJobs(t *testing.T) {
	baseDir := t.TempDir()
	r := NewDetachedRunnerWithDir(baseDir)

	oldDir := filepath.Join(baseDir, "old-job")
	newDir := filepath.Join(baseDir, "new-job")
	if err := os.MkdirAll(oldDir, 0o700); err != nil {
		t.Fatal(err)
	}
	if err := os.MkdirAll(newDir, 0o700); err != nil {
		t.Fatal(err)
	}

	oldExit := filepath.Join(oldDir, "exit_code")
	newExit := filepath.Join(newDir, "exit_code")
	if err := os.WriteFile(oldExit, []byte("0\n"), 0o600); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(newExit, []byte("0\n"), 0o600); err != nil {
		t.Fatal(err)
	}

	past := time.Now().Add(-48 * time.Hour)
	if err := os.Chtimes(oldExit, past, past); err != nil {
		t.Fatal(err)
	}

	if err := r.CleanupOldJobs(24 * time.Hour); err != nil {
		t.Fatalf("CleanupOldJobs failed: %v", err)
	}

	if _, err := os.Stat(oldDir); !os.IsNotExist(err) {
		t.Errorf("expected old-job directory to be removed")
	}
	if _, err := os.Stat(newDir); err != nil {
		t.Errorf("expected new-job directory to remain, got err: %v", err)
	}
}

func shellQuoteForTest(s string) string {
	return "'" + strings.ReplaceAll(s, "'", `'\''`) + "'"
}
