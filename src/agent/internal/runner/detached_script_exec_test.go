package runner

import (
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
	"time"
)

// platformScriptTarget returns the (osType, shell) pair valid on the current
// host plus a script body emitting one stdout line and one stderr line.
func platformScriptTarget(t *testing.T) (osType, shell, stdoutLine, stderrLine string) {
	t.Helper()
	if runtime.GOOS == "windows" {
		return "windows", "powershell", "script-stdout-ok", "script-stderr-warn"
	}
	return "linux", "sh", "script-stdout-ok", "script-stderr-warn"
}

func platformScriptBody(t *testing.T, stdoutLine, stderrLine string) string {
	t.Helper()
	if runtime.GOOS == "windows" {
		return "Write-Output '" + stdoutLine + "'\n[Console]::Error.WriteLine('" + stderrLine + "')\n"
	}
	return "echo '" + stdoutLine + "'\necho '" + stderrLine + "' >&2\n"
}

func startScriptRequest(t *testing.T, jobID string) DetachedScriptRequest {
	t.Helper()
	osType, shell, stdoutLine, stderrLine := platformScriptTarget(t)
	body := platformScriptBody(t, stdoutLine, stderrLine)
	normalized := NormalizeScriptContent(body, runtime.GOOS == "windows")
	return DetachedScriptRequest{
		JobID:               jobID,
		ScriptContent:       body,
		ExpectedSha256:      ComputeScriptSha256(normalized),
		OsType:              osType,
		Shell:               shell,
		TimeoutSeconds:      30,
		SeparateStreams:     true,
		CleanupScriptOnExit: true,
		RunHostID:           "11111111-1111-1111-1111-111111111111",
		HostID:              "22222222-2222-2222-2222-222222222222",
	}
}

// waitForScriptDone polls a separate-stream script job until it converges.
func waitForScriptDone(t *testing.T, r *DetachedRunner, jobID string, timeout time.Duration) DetachedResult {
	t.Helper()
	deadline := time.Now().Add(timeout)
	var (
		stdoutOffset int64
		stderrOffset int64
		last         DetachedResult
	)
	for time.Now().Before(deadline) {
		res := r.PollWithOffsets(jobID, 0, stdoutOffset, stderrOffset, 0)
		last = res
		stdoutOffset = res.NextStdoutOffset
		stderrOffset = res.NextStderrOffset
		switch res.State {
		case "completed", "failed", "cancelled":
			return res
		}
		time.Sleep(50 * time.Millisecond)
	}
	t.Fatalf("timed out waiting for script job %q; last result: %+v", jobID, last)
	return last
}

func TestStartScript_RejectsOsTypeMismatch(t *testing.T) {
	r := NewDetachedRunnerWithDir(t.TempDir())

	req := startScriptRequest(t, "job-os-mismatch")
	// Force the opposite OS target: validation must fail closed.
	wrongOS := "windows"
	if runtime.GOOS == "windows" {
		wrongOS = "linux"
	}
	req.OsType = wrongOS

	res := r.StartScript(req)
	if res.Accepted || res.State != "failed" {
		t.Fatalf("expected fail-closed rejection, got %+v", res)
	}
	if !strings.Contains(res.Error, "OS/shell mismatch") {
		t.Errorf("expected OS/shell mismatch error, got %q", res.Error)
	}
}

func TestStartScript_RejectsShellMismatch(t *testing.T) {
	r := NewDetachedRunnerWithDir(t.TempDir())

	req := startScriptRequest(t, "job-shell-mismatch")
	req.Shell = "powershell"
	if runtime.GOOS != "windows" {
		// On Linux, 'powershell' is not a valid linux shell.
		res := r.StartScript(req)
		if res.Accepted || !strings.Contains(res.Error, "OS/shell mismatch") {
			t.Fatalf("expected fail-closed shell rejection on linux, got %+v", res)
		}
		return
	}

	req.Shell = "bash"
	res := r.StartScript(req)
	if res.Accepted || !strings.Contains(res.Error, "OS/shell mismatch") {
		t.Fatalf("expected fail-closed shell rejection on windows, got %+v", res)
	}
}

func TestStartScript_RejectsShaMismatchAndMissingSha(t *testing.T) {
	r := NewDetachedRunnerWithDir(t.TempDir())

	req := startScriptRequest(t, "job-sha-bad")
	req.ExpectedSha256 = strings.Repeat("ab", 32) // valid length, wrong digest
	res := r.StartScript(req)
	if res.Accepted || !strings.Contains(res.Error, "SHA-256 mismatch") {
		t.Fatalf("expected SHA-256 mismatch rejection, got %+v", res)
	}

	req2 := startScriptRequest(t, "job-sha-missing")
	req2.ExpectedSha256 = ""
	res2 := r.StartScript(req2)
	if res2.Accepted || !strings.Contains(res2.Error, "expectedSha256") {
		t.Fatalf("expected missing-digest rejection, got %+v", res2)
	}
}

func TestStartScript_NormalizesLineEndingsBeforeHashing(t *testing.T) {
	// The backend and the agent must agree on normalization: CRLF input is
	// collapsed to LF on Linux targets before hashing/writing.
	normalized := NormalizeScriptContent("line1\r\nline2\r\n", false)
	if normalized != "line1\nline2\n" {
		t.Errorf("expected LF normalization, got %q", normalized)
	}

	windowsNormalized := NormalizeScriptContent("line1\nline2\r\n", true)
	if windowsNormalized != "line1\r\nline2\r\n" {
		t.Errorf("expected CRLF normalization for windows, got %q", windowsNormalized)
	}

	// A CRLF-staged script must still verify against the LF-normalized digest.
	r := NewDetachedRunnerWithDir(t.TempDir())
	osType, shell, stdoutLine, stderrLine := platformScriptTarget(t)
	body := platformScriptBody(t, stdoutLine, stderrLine)
	crlfBody := strings.ReplaceAll(body, "\n", "\r\n")
	normalizedBody := NormalizeScriptContent(body, runtime.GOOS == "windows")

	req := DetachedScriptRequest{
		JobID:               "job-crlf-normalized",
		ScriptContent:       crlfBody,
		ExpectedSha256:      ComputeScriptSha256(normalizedBody),
		OsType:              osType,
		Shell:               shell,
		SeparateStreams:     true,
		CleanupScriptOnExit: true,
	}
	res := r.StartScript(req)
	if !res.Accepted {
		t.Fatalf("expected CRLF-normalized script to verify and start, got %+v", res)
	}

	final := waitForScriptDone(t, r, req.JobID, 15*time.Second)
	if final.State != "completed" {
		t.Fatalf("expected completed, got %q (%s)", final.State, final.Error)
	}
}

func TestStartScript_SeparateStreamsAndScriptCleanup(t *testing.T) {
	r := NewDetachedRunnerWithDir(t.TempDir())

	_, _, stdoutLine, stderrLine := platformScriptTarget(t)
	req := startScriptRequest(t, "job-separate-streams")
	res := r.StartScript(req)
	if !res.Accepted || res.State != "running" {
		t.Fatalf("unexpected start result: %+v", res)
	}

	// The script file must exist while running (or be gone instantly if the
	// script already finished); poll convergence first.
	final := waitForScriptDone(t, r, req.JobID, 15*time.Second)
	if final.State != "completed" {
		t.Fatalf("expected completed, got %q (%s)", final.State, final.Error)
	}
	if final.ExitCode == nil || *final.ExitCode != 0 {
		t.Fatalf("expected exit code 0, got %v", final.ExitCode)
	}

	jobDir := filepath.Join(r.BaseDir, sanitizeJobIDOrSkip(t, req.JobID))

	// stdout.log carries only stdout; stderr.log only stderr.
	stdoutData, err := os.ReadFile(filepath.Join(jobDir, "stdout.log"))
	if err != nil {
		t.Fatalf("stdout.log missing: %v", err)
	}
	if !strings.Contains(string(stdoutData), stdoutLine) || strings.Contains(string(stdoutData), stderrLine) {
		t.Errorf("stdout.log unexpected content: %q", string(stdoutData))
	}
	stderrData, err := os.ReadFile(filepath.Join(jobDir, "stderr.log"))
	if err != nil {
		t.Fatalf("stderr.log missing: %v", err)
	}
	if !strings.Contains(string(stderrData), stderrLine) || strings.Contains(string(stderrData), stdoutLine) {
		t.Errorf("stderr.log unexpected content: %q", string(stderrData))
	}

	// The script file must be deleted immediately after exit (never left on disk).
	scriptFile := filepath.Join(jobDir, "script.sh")
	if runtime.GOOS == "windows" {
		scriptFile = filepath.Join(jobDir, "script.ps1")
	}
	if _, err := os.Stat(scriptFile); !os.IsNotExist(err) {
		t.Errorf("expected script file to be deleted after exit, stat err=%v", err)
	}

	// Poll reports exact per-stream byte counts.
	pollRes := r.PollWithOffsets(req.JobID, 0, 0, 0, 0)
	if pollRes.StdoutBytes <= 0 || pollRes.StderrBytes <= 0 {
		t.Errorf("expected positive stdout/stderr byte counts, got stdout=%d stderr=%d", pollRes.StdoutBytes, pollRes.StderrBytes)
	}
}

func TestStartScript_CancelKillsProcessTree(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("unix process-group cancel semantics")
	}

	r := NewDetachedRunnerWithDir(t.TempDir())

	body := "echo started\nsleep 120\n"
	req := DetachedScriptRequest{
		JobID:               "job-cancel-me",
		ScriptContent:       body,
		ExpectedSha256:      ComputeScriptSha256(NormalizeScriptContent(body, false)),
		OsType:              "linux",
		Shell:               "sh",
		TimeoutSeconds:      60,
		SeparateStreams:     true,
		CleanupScriptOnExit: true,
	}

	res := r.StartScript(req)
	if !res.Accepted {
		t.Fatalf("unexpected start result: %+v", res)
	}

	// Wait until the script actually started writing its log, then cancel.
	deadline := time.Now().Add(10 * time.Second)
	jobDir := filepath.Join(r.BaseDir, sanitizeJobIDOrSkip(t, req.JobID))
	stdoutPath := filepath.Join(jobDir, "stdout.log")
	for time.Now().Before(deadline) {
		if data, err := os.ReadFile(stdoutPath); err == nil && strings.Contains(string(data), "started") {
			break
		}
		time.Sleep(100 * time.Millisecond)
	}

	canceled, err := r.Cancel(req.JobID)
	if err != nil {
		t.Fatalf("Cancel returned error: %v", err)
	}
	if !canceled {
		t.Fatalf("expected Cancel to report the job as canceled")
	}

	// The job must converge to 'cancelled' quickly (not hang for 120s).
	finalDeadline := time.Now().Add(15 * time.Second)
	var last DetachedResult
	for time.Now().Before(finalDeadline) {
		last = r.PollWithOffsets(req.JobID, 0, 0, 0, 0)
		if last.State == "cancelled" {
			break
		}
		time.Sleep(100 * time.Millisecond)
	}
	if last.State != "cancelled" || !last.Canceled {
		t.Fatalf("expected state=cancelled after cancel, got %+v", last)
	}

	// The sleep process must actually be dead.
	deadline = time.Now().Add(5 * time.Second)
	for time.Now().Before(deadline) {
		if !sleepProcessRunning("sleep 120") {
			return
		}
		time.Sleep(200 * time.Millisecond)
	}
	t.Errorf("sleep 120 process still running after cancel")
}

func sleepProcessRunning(marker string) bool {
	entries, err := os.ReadDir("/proc")
	if err != nil {
		return false
	}
	for _, e := range entries {
		if !e.IsDir() {
			continue
		}
		data, err := os.ReadFile(filepath.Join("/proc", e.Name(), "cmdline"))
		if err != nil {
			continue
		}
		if strings.Contains(string(data), marker) {
			return true
		}
	}
	return false
}

func TestStartScript_TimeoutWatchdogFires(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("unix watchdog semantics")
	}

	r := NewDetachedRunnerWithDir(t.TempDir())

	body := "echo beginning\nsleep 120\n"
	req := DetachedScriptRequest{
		JobID:               "job-timeout-watchdog",
		ScriptContent:       body,
		ExpectedSha256:      ComputeScriptSha256(NormalizeScriptContent(body, false)),
		OsType:              "linux",
		Shell:               "sh",
		TimeoutSeconds:      2,
		SeparateStreams:     true,
		CleanupScriptOnExit: true,
	}

	res := r.StartScript(req)
	if !res.Accepted {
		t.Fatalf("unexpected start result: %+v", res)
	}

	// 2s watchdog + 5s grace + margin.
	final := waitForScriptDone(t, r, req.JobID, 20*time.Second)
	if !final.TimedOut {
		t.Errorf("expected TimedOut=true, got %+v", final)
	}
	if final.ExitCode == nil || *final.ExitCode != 124 {
		t.Errorf("expected exit code 124 on timeout, got %v", final.ExitCode)
	}
	if final.State != "failed" {
		t.Errorf("expected state=failed for a timed-out script, got %q", final.State)
	}
}

func TestBuildUnixScriptWrapperScript_Contract(t *testing.T) {
	script := buildUnixScriptWrapperScript(`/var/lib/jobs/job-1`, "sh", `/var/lib/jobs/job-1/script.sh`, 30, true, true)

	for _, want := range []string{
		"#!/bin/sh\n",
		`JOB_DIR='/var/lib/jobs/job-1'`,
		"trap '",
		"TERM INT HUP",
		`'sh' '/var/lib/jobs/job-1/script.sh' >> "$JOB_DIR/stdout.log" 2>> "$JOB_DIR/stderr.log" &`,
		"sleep 30",
		"timed_out",
		"kill -TERM -$$",
		`if [ -f "$JOB_DIR/timed_out" ]; then EC=124; else EC=130; fi`,
		`if [ -f "$JOB_DIR/cancelled" ]; then EC=130; fi`,
		`printf '%s\n' "$EC" > "$JOB_DIR/exit_code.tmp"`,
		`rm -f "$SCRIPT_PATH"`,
		`exit "$EC"`,
	} {
		if !strings.Contains(script, want) {
			t.Errorf("expected unix script wrapper to contain %q, got:\n%s", want, script)
		}
	}

	// Merged-stream layout keeps the legacy output.log contract.
	merged := buildUnixScriptWrapperScript(`/jobs/job-2`, "bash", `/jobs/job-2/script.sh`, 0, false, false)
	if !strings.Contains(merged, `>> "$JOB_DIR/output.log" 2>&1 &`) {
		t.Errorf("expected merged wrapper to append to output.log, got:\n%s", merged)
	}
	if strings.Contains(merged, "sleep ") {
		t.Errorf("expected no watchdog when timeout is 0, got:\n%s", merged)
	}
	if strings.Contains(merged, `rm -f "$SCRIPT_PATH"`) {
		t.Errorf("expected no script cleanup when disabled, got:\n%s", merged)
	}
}

func TestBuildWindowsScriptWrapperScript_Contract(t *testing.T) {
	script := buildWindowsScriptWrapperScript(
		`C:\jobs\job-1`, "powershell.exe", `C:\jobs\job-1\script.ps1`,
		`-NoProfile -NonInteractive -ExecutionPolicy Bypass -File C:\jobs\job-1\script.ps1`,
		45, true, true)

	for _, want := range []string{
		"$jobDir = 'C:\\jobs\\job-1'",
		"$scriptPath = 'C:\\jobs\\job-1\\script.ps1'",
		"$psi.FileName = 'powershell.exe'",
		"New-Object System.IO.FileStream($outLog, [System.IO.FileMode]::Append, [System.IO.FileAccess]::Write, [System.IO.FileShare]::ReadWrite, 1)",
		"$proc.WaitForExit(45000)",
		"taskkill.exe /PID $proc.Id /T /F",
		"timed_out",
		"Remove-Item -Path $scriptPath -Force -ErrorAction SilentlyContinue",
		"if (Test-Path (Join-Path $jobDir 'cancelled')) { $exitCode = 130 }",
		"exit $exitCode",
	} {
		if !strings.Contains(script, want) {
			t.Errorf("expected windows script wrapper to contain %q, got:\n%s", want, script)
		}
	}

	// Separate streams must open BOTH stdout.log and stderr.log with 1-byte buffers.
	if strings.Count(script, "[System.IO.FileShare]::ReadWrite, 1)") != 2 {
		t.Errorf("expected two 1-byte-buffered FileStreams (stdout+stderr), got:\n%s", script)
	}
}

func TestNormalizeScriptContent_ShaDeterminism(t *testing.T) {
	// Identical logical scripts with different line endings must produce the
	// same normalized digest (the approval invariant).
	lf := "echo one\necho two\n"
	crlf := "echo one\r\necho two\r\n"

	if ComputeScriptSha256(NormalizeScriptContent(lf, false)) !=
		ComputeScriptSha256(NormalizeScriptContent(crlf, false)) {
		t.Error("LF and CRLF inputs must normalize to the same digest on linux targets")
	}

	if ComputeScriptSha256(NormalizeScriptContent(lf, true)) !=
		ComputeScriptSha256(NormalizeScriptContent(crlf, true)) {
		t.Error("LF and CRLF inputs must normalize to the same digest on windows targets")
	}

	// Cross-target digests differ (CRLF vs LF) — the backend hashes with the
	// run's osType, the agent with runtime.GOOS (validated equal).
	if ComputeScriptSha256(NormalizeScriptContent(lf, false)) ==
		ComputeScriptSha256(NormalizeScriptContent(lf, true)) {
		t.Error("linux and windows normalization must differ for multiline scripts")
	}
}

func sanitizeJobIDOrSkip(t *testing.T, jobID string) string {
	t.Helper()
	sanitized, err := sanitizeJobID(jobID)
	if err != nil {
		t.Fatalf("sanitizeJobID(%q): %v", jobID, err)
	}
	return sanitized
}
