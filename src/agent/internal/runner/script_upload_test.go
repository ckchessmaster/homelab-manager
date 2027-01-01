package runner

import (
	"bytes"
	"compress/gzip"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"io"
	"mime"
	"mime/multipart"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"
)

func TestGzipFile_StreamsAndHashes(t *testing.T) {
	dir := t.TempDir()
	src := filepath.Join(dir, "stdout.log")
	content := "line one\nline two\nünicode ✓\n"
	if err := os.WriteFile(src, []byte(content), 0o600); err != nil {
		t.Fatal(err)
	}

	dst := filepath.Join(dir, "stdout.log.gz")
	sha, err := gzipFile(src, dst)
	if err != nil {
		t.Fatalf("gzipFile: %v", err)
	}

	want := sha256.Sum256([]byte(content))
	if sha != hex.EncodeToString(want[:]) {
		t.Errorf("sha256 mismatch: got %s want %s", sha, hex.EncodeToString(want[:]))
	}

	f, err := os.Open(dst)
	if err != nil {
		t.Fatal(err)
	}
	defer f.Close()
	zr, err := gzip.NewReader(f)
	if err != nil {
		t.Fatalf("not valid gzip: %v", err)
	}
	decompressed, err := io.ReadAll(zr)
	if err != nil {
		t.Fatal(err)
	}
	if string(decompressed) != content {
		t.Errorf("decompressed content mismatch: %q", string(decompressed))
	}

	// Atomic rename must not leave the temp file behind.
	if _, err := os.Stat(dst + ".tmp"); !os.IsNotExist(err) {
		t.Errorf("expected temp file to be renamed away, stat err=%v", err)
	}
}

func TestResolveUploadURL(t *testing.T) {
	u := &ScriptLogUploader{APIBaseURL: "https://cp.example.com/"}

	derived := u.resolveUploadURL(&DetachedJobMeta{HostID: "h-1", RunHostID: "r-1"})
	if derived != "https://cp.example.com/api/v1/agents/h-1/script-runs/r-1/logs" {
		t.Errorf("unexpected derived URL: %s", derived)
	}

	explicit := u.resolveUploadURL(&DetachedJobMeta{UploadLogURL: "https://other/logs", HostID: "h", RunHostID: "r"})
	if explicit != "https://other/logs" {
		t.Errorf("expected explicit URL to win, got %s", explicit)
	}

	if got := u.resolveUploadURL(&DetachedJobMeta{}); got != "" {
		t.Errorf("expected empty URL when ids missing, got %s", got)
	}
}

// captureServer records what the fake backend received (mutex-guarded: the
// handler runs on server goroutines while assertions run on the test goroutine).
type captureServer struct {
	mu       sync.Mutex
	requests int
	captured struct {
		stdoutGz   []byte
		stderrGz   []byte
		jobID      string
		stdoutSha  string
		stderrSha  string
		authHeader string
	}
	responses []int
	server    *httptest.Server
}

func newCaptureServer(t *testing.T, responses ...int) *captureServer {
	t.Helper()
	cs := &captureServer{responses: responses}
	cs.server = httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		cs.mu.Lock()
		idx := cs.requests
		cs.requests++
		cs.captured.authHeader = r.Header.Get("Authorization")
		cs.mu.Unlock()

		_, params, err := mime.ParseMediaType(r.Header.Get("Content-Type"))
		if err != nil {
			w.WriteHeader(http.StatusBadRequest)
			return
		}
		mr := multipart.NewReader(r.Body, params["boundary"])
		for {
			part, err := mr.NextPart()
			if err == io.EOF {
				break
			}
			if err != nil {
				w.WriteHeader(http.StatusBadRequest)
				return
			}
			data, _ := io.ReadAll(part)
			cs.mu.Lock()
			switch part.FormName() {
			case "stdout":
				cs.captured.stdoutGz = data
			case "stderr":
				cs.captured.stderrGz = data
			case "jobId":
				cs.captured.jobID = string(data)
			}
			cs.mu.Unlock()
		}
		cs.mu.Lock()
		cs.captured.stdoutSha = r.Header.Get("X-Stdout-Sha256")
		cs.captured.stderrSha = r.Header.Get("X-Stderr-Sha256")
		cs.mu.Unlock()

		status := http.StatusOK
		if idx < len(cs.responses) {
			status = cs.responses[idx]
		}
		w.WriteHeader(status)
	}))
	t.Cleanup(cs.server.Close)
	return cs
}

func (cs *captureServer) snapshot() (requests int, jobID string, stdoutGz, stderrGz []byte, stdoutSha string) {
	cs.mu.Lock()
	defer cs.mu.Unlock()
	return cs.requests, cs.captured.jobID, cs.captured.stdoutGz, cs.captured.stderrGz, cs.captured.stdoutSha
}

func TestUploadLogs_SuccessWritesMarkerAndDeletesGz(t *testing.T) {
	dir := t.TempDir()
	jobDir := filepath.Join(dir, "job-1")
	if err := os.MkdirAll(jobDir, 0o700); err != nil {
		t.Fatal(err)
	}
	stdoutContent := "hello stdout\n"
	stderrContent := "hello stderr\n"
	if err := os.WriteFile(filepath.Join(jobDir, "stdout.log"), []byte(stdoutContent), 0o600); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(jobDir, "stderr.log"), []byte(stderrContent), 0o600); err != nil {
		t.Fatal(err)
	}

	cs := newCaptureServer(t, http.StatusOK)

	u := &ScriptLogUploader{
		Runner: NewDetachedRunnerWithDir(dir),
		Client: cs.server.Client(),
	}
	meta := &DetachedJobMeta{
		JobID:           "job-1",
		SeparateStreams: true,
		UploadLogURL:    cs.server.URL,
	}

	u.uploadLogs(context.Background(), "job-1", meta)

	_, jobID, stdoutGz, stderrGz, stdoutSha := cs.snapshot()
	if jobID != "job-1" {
		t.Errorf("expected jobId form field 'job-1', got %q", jobID)
	}
	if len(stdoutGz) < 2 || stdoutGz[0] != 0x1f || stdoutGz[1] != 0x8b {
		t.Errorf("expected gzip magic bytes in stdout part, got %x", stdoutGz)
	}
	if len(stderrGz) < 2 {
		t.Fatalf("expected stderr part, got %d bytes", len(stderrGz))
	}

	wantStdout := sha256.Sum256([]byte(stdoutContent))
	if stdoutSha != hex.EncodeToString(wantStdout[:]) {
		t.Errorf("stdout sha header mismatch: %s", stdoutSha)
	}

	// Success marker written; .gz temps deleted; raw logs remain for cleanup.
	if !fileExists(filepath.Join(jobDir, scriptUploadMarker)) {
		t.Error("expected logs_uploaded marker")
	}
	if _, err := os.Stat(filepath.Join(jobDir, "stdout.log.gz")); !os.IsNotExist(err) {
		t.Error("expected stdout.log.gz deleted after upload")
	}
	if _, err := os.Stat(filepath.Join(jobDir, "stdout.log")); err != nil {
		t.Error("expected raw stdout.log to remain on disk")
	}
}

func TestUploadLogs_Permanent401MarksFailedWithoutRetry(t *testing.T) {
	dir := t.TempDir()
	jobDir := filepath.Join(dir, "job-401")
	if err := os.MkdirAll(jobDir, 0o700); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(jobDir, "stdout.log"), []byte("data\n"), 0o600); err != nil {
		t.Fatal(err)
	}

	cs := newCaptureServer(t, http.StatusUnauthorized)

	u := &ScriptLogUploader{Runner: NewDetachedRunnerWithDir(dir), Client: cs.server.Client()}
	meta := &DetachedJobMeta{JobID: "job-401", SeparateStreams: true, UploadLogURL: cs.server.URL}

	u.uploadLogs(context.Background(), "job-401", meta)

	requests, _, _, _, _ := cs.snapshot()
	if requests != 1 {
		t.Errorf("expected exactly 1 request (401 is permanent), got %d", requests)
	}
	if !fileExists(filepath.Join(jobDir, scriptUploadFailedMarker)) {
		t.Error("expected upload_failed marker after permanent 401")
	}
	if fileExists(filepath.Join(jobDir, scriptUploadMarker)) {
		t.Error("did not expect success marker after 401")
	}
}

func TestUploadLogs_RetriesTransient500ThenSucceeds(t *testing.T) {
	dir := t.TempDir()
	jobDir := filepath.Join(dir, "job-retry")
	if err := os.MkdirAll(jobDir, 0o700); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(filepath.Join(jobDir, "stdout.log"), []byte("data\n"), 0o600); err != nil {
		t.Fatal(err)
	}

	cs := newCaptureServer(t,
		http.StatusInternalServerError,
		http.StatusServiceUnavailable,
		http.StatusOK)

	// Shorten the retry backoff for test speed (restore afterwards).
	original := scriptUploadBackoff
	scriptUploadBackoff = []time.Duration{10 * time.Millisecond, 10 * time.Millisecond, 10 * time.Millisecond, 10 * time.Millisecond, 10 * time.Millisecond}
	defer func() { scriptUploadBackoff = original }()

	u := &ScriptLogUploader{Runner: NewDetachedRunnerWithDir(dir), Client: cs.server.Client()}
	meta := &DetachedJobMeta{JobID: "job-retry", SeparateStreams: true, UploadLogURL: cs.server.URL}

	u.uploadLogs(context.Background(), "job-retry", meta)

	requests, _, _, _, _ := cs.snapshot()
	if requests != 3 {
		t.Errorf("expected 3 requests (500, 503, 200), got %d", requests)
	}
	if !fileExists(filepath.Join(jobDir, scriptUploadMarker)) {
		t.Error("expected logs_uploaded marker after retry succeeded")
	}
}

func TestWatchAndUpload_EndToEnd(t *testing.T) {
	dir := t.TempDir()

	cs := newCaptureServer(t, http.StatusOK)

	originalInterval := scriptUploadPollInterval
	scriptUploadPollInterval = 50 * time.Millisecond
	defer func() { scriptUploadPollInterval = originalInterval }()

	detached := NewDetachedRunnerWithDir(dir)
	u := &ScriptLogUploader{
		Runner: detached,
		Client: cs.server.Client(),
	}

	osType, shell, stdoutLine, stderrLine := platformScriptTarget(t)
	body := platformScriptBody(t, stdoutLine, stderrLine)
	req := DetachedScriptRequest{
		JobID:           "job-e2e-upload",
		ScriptContent:   body,
		ExpectedSha256:  ComputeScriptSha256(NormalizeScriptContent(body, false)),
		OsType:          osType,
		Shell:           shell,
		TimeoutSeconds:  30,
		SeparateStreams: true,
		HostID:          "33333333-3333-3333-3333-333333333333",
		RunHostID:       "44444444-4444-4444-4444-444444444444",
		UploadLogURL:    cs.server.URL,
	}

	start := detached.StartScript(req)
	if !start.Accepted {
		t.Fatalf("start failed: %+v", start)
	}

	// WatchAndUpload blocks until convergence + upload; the job finishes fast.
	done := make(chan struct{})
	go func() {
		u.WatchAndUpload(context.Background(), req.JobID)
		close(done)
	}()

	select {
	case <-done:
	case <-time.After(30 * time.Second):
		t.Fatal("WatchAndUpload did not complete in time")
	}

	_, jobID, stdoutGz, stderrGz, _ := cs.snapshot()
	if jobID != req.JobID {
		t.Errorf("expected jobId %q, got %q", req.JobID, jobID)
	}

	// Decompress the uploaded stdout and verify the script's stdout line landed
	// there (and stderr content did NOT leak into it).
	zr, err := gzip.NewReader(bytes.NewReader(stdoutGz))
	if err != nil {
		t.Fatalf("uploaded stdout is not gzip: %v", err)
	}
	stdoutData, _ := io.ReadAll(zr)
	if !strings.Contains(string(stdoutData), stdoutLine) {
		t.Errorf("uploaded stdout missing %q: %q", stdoutLine, string(stdoutData))
	}
	if strings.Contains(string(stdoutData), stderrLine) {
		t.Errorf("uploaded stdout leaked stderr content: %q", string(stdoutData))
	}

	zrErr, err := gzip.NewReader(bytes.NewReader(stderrGz))
	if err != nil {
		t.Fatalf("uploaded stderr is not gzip: %v", err)
	}
	stderrData, _ := io.ReadAll(zrErr)
	if !strings.Contains(string(stderrData), stderrLine) {
		t.Errorf("uploaded stderr missing %q: %q", stderrLine, string(stderrData))
	}

	// The logs_uploaded marker lives in the job dir.
	jobDir := filepath.Join(dir, sanitizeJobIDOrSkip(t, req.JobID))
	if !fileExists(filepath.Join(jobDir, scriptUploadMarker)) {
		t.Error("expected logs_uploaded marker after end-to-end upload")
	}
}
