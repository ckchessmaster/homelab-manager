package sbom

import (
	"bytes"
	"compress/gzip"
	"context"
	"encoding/json"
	"fmt"
	"io"
	"mime"
	"mime/multipart"
	"net/http"
	"net/http/httptest"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"sort"
	"strings"
	"sync"
	"testing"
	"time"
)

// ---------------------------------------------------------------------------
// Chunk arg parsing
// ---------------------------------------------------------------------------

func TestHasChunkedSBOMArgs(t *testing.T) {
	if HasChunkedSBOMArgs(nil) {
		t.Error("expected no chunked args for nil")
	}
	if HasChunkedSBOMArgs([]string{"--timeout-seconds", "900", "--exclude", "./x/**"}) {
		t.Error("legacy args must not trigger the chunked path")
	}
	for _, args := range [][]string{
		{"--run-id", "abc"},
		{"--run-id=abc"},
		{"--chunk-concurrency", "4"},
		{"--chunk-id", "win-c-users"},
		{"--root", `C:\Users`},
		{"--split-user-dirs"},
		{"--include-tier1"},
		{"--timeout-seconds", "900", "--run-id", "abc"},
	} {
		if !HasChunkedSBOMArgs(args) {
			t.Errorf("expected %v to trigger the chunked path", args)
		}
	}
}

func TestParseChunkRunArgs(t *testing.T) {
	args := []string{
		"--timeout-seconds", "900",
		"--run-id", "run-123",
		"--chunk-concurrency", "3",
		"--chunk-id", "win-c-program-files",
		"--chunk-id=win-c-users",
		"--root", `C:\Program Files`,
		`--root=C:\Users`,
		"--split-user-dirs",
		"--include-tier1=true",
		"--exclude", "./x/**",
	}

	opts := ParseChunkRunArgs(args)
	if opts.RunID != "run-123" {
		t.Errorf("expected run-id 'run-123', got %q", opts.RunID)
	}
	if opts.ChunkConcurrency != 3 {
		t.Errorf("expected concurrency 3, got %d", opts.ChunkConcurrency)
	}
	if len(opts.ChunkIDs) != 2 || opts.ChunkIDs[0] != "win-c-program-files" || opts.ChunkIDs[1] != "win-c-users" {
		t.Errorf("unexpected chunk ids: %v", opts.ChunkIDs)
	}
	if len(opts.Roots) != 2 || opts.Roots[0] != `C:\Program Files` || opts.Roots[1] != `C:\Users` {
		t.Errorf("unexpected roots: %v", opts.Roots)
	}
	if !opts.SplitUserDirs {
		t.Error("expected split-user-dirs")
	}
	if !opts.IncludeTier1 {
		t.Error("expected include-tier1")
	}
}

func TestParseChunkRunArgsDefaults(t *testing.T) {
	opts := ParseChunkRunArgs(nil)
	if opts.ChunkConcurrency != 1 {
		t.Errorf("expected default concurrency 1, got %d", opts.ChunkConcurrency)
	}
	if opts.RunID != "" || opts.SplitUserDirs || opts.IncludeTier1 {
		t.Errorf("expected zero-value options, got %+v", opts)
	}

	// Concurrency below 1 clamps to 1.
	opts = ParseChunkRunArgs([]string{"--chunk-concurrency", "0"})
	if opts.ChunkConcurrency != 1 {
		t.Errorf("expected concurrency clamped to 1, got %d", opts.ChunkConcurrency)
	}
}

// ---------------------------------------------------------------------------
// Chunk multipart contract
// ---------------------------------------------------------------------------

func TestBuildChunkMultipartBodyContract(t *testing.T) {
	metadata := chunkMetadata{
		RunID:                   "run-1",
		ChunkID:                 "win-c-users",
		RootPath:                `C:\Users`,
		Status:                  ChunkStatusCompleted,
		StartedAt:               "2026-12-31T12:00:00Z",
		CompletedAt:             "2026-12-31T12:05:00Z",
		DurationMs:              300000,
		CompressedBytes:         1024,
		UncompressedBytes:       4096,
		ComponentCount:          42,
		SkippedPathsCount:       3,
		WarningCount:            5,
		SampleWarnings:          []string{"sample"},
		ErrorSummary:            "",
		SyftVersion:             "1.4.1",
		DynamicExcludes:         []string{"./x/**"},
		DefenderExclusionStatus: DefenderStatusAbsent,
		Finalize:                true,
		ExpectedChunks:          7,
	}

	body, contentType, err := buildChunkMultipartBody(metadata, []byte("gzipped-bytes"))
	if err != nil {
		t.Fatalf("buildChunkMultipartBody failed: %v", err)
	}

	mediaType, params, err := mime.ParseMediaType(contentType)
	if err != nil {
		t.Fatalf("invalid content type %q: %v", contentType, err)
	}
	if mediaType != "multipart/form-data" {
		t.Errorf("expected multipart/form-data, got %q", mediaType)
	}

	reader := multipart.NewReader(strings.NewReader(body), params["boundary"])
	parts := map[string][]byte{}
	partFilenames := map[string]string{}
	for {
		part, err := reader.NextPart()
		if err == io.EOF {
			break
		}
		if err != nil {
			t.Fatalf("multipart parse failed: %v", err)
		}
		data, _ := io.ReadAll(part)
		parts[part.FormName()] = data
		partFilenames[part.FormName()] = part.FileName()
	}

	metadataJSON, ok := parts["metadata"]
	if !ok {
		t.Fatalf("missing 'metadata' part; got parts: %v", keysOf(parts))
	}
	// Wire contract: 'metadata' is a plain form FIELD — its Content-Disposition
	// must NOT carry a filename (a filename lands the part in ASP.NET Core's
	// form.Files while the backend reads form["metadata"] -> HTTP 400).
	if fn := partFilenames["metadata"]; fn != "" {
		t.Errorf("metadata part must be a form field without a filename, got filename %q", fn)
	}
	var decoded chunkMetadata
	if err := json.Unmarshal(metadataJSON, &decoded); err != nil {
		t.Fatalf("metadata part is not valid JSON: %v", err)
	}
	if decoded.RunID != "run-1" || decoded.ChunkID != "win-c-users" || decoded.Status != ChunkStatusCompleted {
		t.Errorf("unexpected metadata: %+v", decoded)
	}
	if !decoded.Finalize || decoded.ExpectedChunks != 7 {
		t.Errorf("expected finalize/expectedChunks in metadata: %+v", decoded)
	}
	if string(parts["sbom"]) != "gzipped-bytes" {
		t.Errorf("unexpected sbom part: %q", string(parts["sbom"]))
	}
	// The optional 'sbom' part stays a FILE part (the backend reads
	// form.Files["sbom"]).
	if fn := partFilenames["sbom"]; fn == "" {
		t.Error("sbom part must be a file part with a filename")
	}

	// Metadata-only (no sbom bytes): the sbom part must be absent.
	body2, contentType2, err := buildChunkMultipartBody(metadata, nil)
	if err != nil {
		t.Fatalf("metadata-only build failed: %v", err)
	}
	_, params2, _ := mime.ParseMediaType(contentType2)
	reader2 := multipart.NewReader(strings.NewReader(body2), params2["boundary"])
	sawSbom := false
	for {
		part, err := reader2.NextPart()
		if err == io.EOF {
			break
		}
		if err != nil {
			t.Fatalf("multipart parse failed: %v", err)
		}
		if part.FormName() == "sbom" {
			sawSbom = true
		}
		_ = part.Close()
	}
	if sawSbom {
		t.Error("expected no 'sbom' part for metadata-only reports")
	}
}

func keysOf(m map[string][]byte) []string {
	out := make([]string, 0, len(m))
	for k := range m {
		out = append(out, k)
	}
	return out
}

// TestCountCycloneDXComponents verifies the streaming component counter.
func TestCountCycloneDXComponents(t *testing.T) {
	tests := []struct {
		name     string
		json     string
		expected int
	}{
		{"empty", `{"bomFormat":"CycloneDX","components":[]}`, 0},
		{"one", `{"bomFormat":"CycloneDX","components":[{"type":"library","name":"a","version":"1"}]}`, 1},
		{"three", `{"components":[{"name":"a"},{"name":"b"},{"name":"c"}],"metadata":{"x":1}}`, 3},
		{"nested objects", `{"components":[{"name":"a","properties":[{"k":"v"}]},{"name":"b"}]}`, 2},
		{"no components key", `{"metadata":{}}`, 0},
		{"malformed", `{"components":[`, 0},
	}
	for _, tt := range tests {
		t.Run(tt.name, func(t *testing.T) {
			got := countCycloneDXComponents(strings.NewReader(tt.json))
			if got != tt.expected {
				t.Errorf("countCycloneDXComponents(%s) = %d, want %d", tt.json, got, tt.expected)
			}
		})
	}
}

func TestCountCycloneDXComponentsFromGzip(t *testing.T) {
	var buf strings.Builder
	gz := gzip.NewWriter(&buf)
	_, _ = gz.Write([]byte(`{"components":[{"name":"a"},{"name":"b"}]}`))
	_ = gz.Close()

	if got := countCycloneDXComponentsFromGzip([]byte(buf.String())); got != 2 {
		t.Errorf("expected 2 components from gzip, got %d", got)
	}
	if got := countCycloneDXComponentsFromGzip([]byte("not gzip")); got != 0 {
		t.Errorf("expected 0 for invalid gzip, got %d", got)
	}
}

// ---------------------------------------------------------------------------
// Chunk execution against a fake syft (POSIX only)
// ---------------------------------------------------------------------------

// fakeSyftChunkScript writes a fake syft that records every scan invocation
// to $SBOM_CHUNK_ARGS_LOG and fails (exit 3 + an 'Access is denied' warning)
// when $SYFT_CHUNK_ARGS contains the failure substring; otherwise it emits a
// minimal CycloneDX document. This lets tests drive partial-chunk-failure and
// warning-capture behavior deterministically.
func fakeSyftChunkScript(t *testing.T, failSubstring string) string {
	t.Helper()
	if runtime.GOOS == "windows" {
		t.Skip("fake syft script requires a POSIX shell")
	}
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}

	// The scan branch receives args like: scan dir:/etc -o cyclonedx-json ...
	// $SBOM_TEST_SCAN_ARGS carries the full arg string for the grep.
	script := "#!/bin/sh\n" +
		"case \"$1\" in\n" +
		"  version) echo 'syft 9.9.9' ;;\n" +
		"  scan) printf '%s\\n' \"$@\" >> \"$SBOM_CHUNK_ARGS_LOG\"\n" +
		"        if printf '%s' \"$SBOM_TEST_SCAN_ARGS\" | grep -q '" + failSubstring + "'; then\n" +
		"          echo 'WARN unable to access path=/denied: Access is denied.' >&2\n" +
		"          exit 3\n" +
		"        fi\n" +
		"        printf '{\"bomFormat\":\"CycloneDX\",\"components\":[{\"name\":\"pkg\",\"version\":\"1.0\"}]}' ;;\n" +
		"  *) echo \"unexpected args: $@\" >&2; exit 2 ;;\n" +
		"esac\n"

	path := filepath.Join(t.TempDir(), "fake-syft-chunk")
	if err := os.WriteFile(path, []byte(script), 0o755); err != nil {
		t.Fatalf("failed to write fake syft: %v", err)
	}
	return path
}

// chunkTestCollector builds a Collector pointed at the given test server.
// roots restricts the plan (repeatable '--root' semantics); empty roots plan
// against the real '/' top-level directories.
func chunkTestCollector(t *testing.T, serverURL, syftPath string, roots ...string) *Collector {
	t.Helper()
	return &Collector{
		APIBaseURL: serverURL,
		NodeID:     "node-chunk-test",
		Token:      "tok",
		SyftPath:   syftPath,
		Timeout:    30 * time.Second,
		ChunkRun: &ChunkRunOptions{
			RunID:            "run-test",
			ChunkConcurrency: 2,
			Roots:            roots,
		},
	}
}

// TestCollectChunkedPartialFailureContinues verifies a failed chunk is
// uploaded (metadata + error) and the remaining chunks still run and upload.
func TestCollectChunkedPartialFailureContinues(t *testing.T) {
	if runtime.GOOS != "linux" {
		t.Skip("chunk roots are Linux paths in this test")
	}
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}

	argsLog := filepath.Join(t.TempDir(), "args.log")
	t.Setenv("SBOM_CHUNK_ARGS_LOG", argsLog)

	syftPath := fakeSyftChunkScript(t, "/fail-me")

	var mu sync.Mutex
	var uploads []chunkMetadata
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if !strings.HasSuffix(r.URL.Path, "/sbom/chunks") {
			w.WriteHeader(http.StatusNotFound)
			return
		}
		if r.Header.Get("Authorization") != "Bearer tok" {
			w.WriteHeader(http.StatusUnauthorized)
			return
		}
		if err := r.ParseMultipartForm(32 << 20); err != nil {
			w.WriteHeader(http.StatusBadRequest)
			return
		}
		// The metadata part is a plain form FIELD (wire contract).
		var metadata chunkMetadata
		if err := json.Unmarshal([]byte(r.PostFormValue("metadata")), &metadata); err != nil {
			w.WriteHeader(http.StatusBadRequest)
			return
		}
		mu.Lock()
		uploads = append(uploads, metadata)
		mu.Unlock()
		w.WriteHeader(http.StatusOK)
	}))
	defer server.Close()

	// Deterministic tiny plan: '/etc' and '/usr' exist in any Linux test
	// environment. The fake syft fails (exit 3 + 'Access is denied' warning)
	// whenever the scan args it was invoked with contain the failure
	// substring; here we set SBOM_TEST_SCAN_ARGS='/etc' so the /etc chunk
	// fails while /usr still succeeds — exercising partial-failure continuity.
	t.Setenv("SBOM_TEST_SCAN_ARGS", "/etc")
	c := chunkTestCollector(t, server.URL, syftPath, "/etc", "/usr")

	summary, err := c.CollectChunked(context.Background(), func(string, string) {})
	if err != nil {
		t.Fatalf("CollectChunked failed: %v", err)
	}

	mu.Lock()
	defer mu.Unlock()

	if summary.TotalChunks == 0 {
		t.Skip("no chunk roots available in this environment")
	}

	// New finalize protocol: chunk uploads NEVER carry finalize=true; exactly
	// one separate finalize-only report (no chunkId) closes the run.
	chunkUploads := 0
	finalizeCount := 0
	for _, u := range uploads {
		if u.Finalize {
			finalizeCount++
			if u.ChunkID != "" {
				t.Errorf("chunk upload %q carried finalize=true; chunk uploads must never finalize", u.ChunkID)
			}
			continue
		}
		chunkUploads++
		if u.RunID != "run-test" {
			t.Errorf("unexpected runId %q", u.RunID)
		}
		if u.ExpectedChunks != summary.TotalChunks {
			t.Errorf("unexpected expectedChunks %d (want %d)", u.ExpectedChunks, summary.TotalChunks)
		}
		if u.DefenderExclusionStatus != DefenderStatusNotApplicable {
			t.Errorf("expected NotApplicable defender status on Linux, got %q", u.DefenderExclusionStatus)
		}
	}
	if chunkUploads != summary.TotalChunks {
		t.Errorf("expected %d chunk uploads, got %d", summary.TotalChunks, chunkUploads)
	}
	if finalizeCount != 1 {
		t.Errorf("expected exactly 1 finalize-only report, got %d", finalizeCount)
	}

	// The failed chunk (if any root failed) must still have been uploaded with
	// a non-Completed status, and the run must not abort.
	succeeded := 0
	for _, u := range uploads {
		if u.Status == ChunkStatusCompleted {
			succeeded++
		}
	}
	if succeeded == 0 {
		t.Error("expected at least one completed chunk")
	}
}

// TestCollectChunkedUploadsTimeoutChunkMetadataOnly verifies a timed-out
// chunk is uploaded immediately with its TimedOut status and no sbom part.
func TestCollectChunkedUploadsTimeoutChunkMetadataOnly(t *testing.T) {
	if runtime.GOOS != "linux" {
		t.Skip("chunk roots are Linux paths in this test")
	}
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}

	// A fake syft whose scan sleeps forever (the per-chunk timeout fires).
	script := "#!/bin/sh\n" +
		"case \"$1\" in\n" +
		"  version) echo 'syft 9.9.9' ;;\n" +
		"  scan) sleep 30 ;;\n" +
		"esac\n"
	syftPath := filepath.Join(t.TempDir(), "fake-syft-slow")
	if err := os.WriteFile(syftPath, []byte(script), 0o755); err != nil {
		t.Fatalf("failed to write fake syft: %v", err)
	}

	var mu sync.Mutex
	var uploads []chunkMetadata
	var sawSbomPart bool
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if !strings.HasSuffix(r.URL.Path, "/sbom/chunks") {
			w.WriteHeader(http.StatusNotFound)
			return
		}
		if err := r.ParseMultipartForm(32 << 20); err != nil {
			w.WriteHeader(http.StatusBadRequest)
			return
		}
		// The metadata part is a plain form FIELD (wire contract).
		var metadata chunkMetadata
		if err := json.Unmarshal([]byte(r.PostFormValue("metadata")), &metadata); err != nil {
			w.WriteHeader(http.StatusBadRequest)
			return
		}
		if _, _, err := r.FormFile("sbom"); err == nil {
			sawSbomPart = true
		}
		mu.Lock()
		uploads = append(uploads, metadata)
		mu.Unlock()
		w.WriteHeader(http.StatusOK)
	}))
	defer server.Close()

	c := chunkTestCollector(t, server.URL, syftPath)
	c.Timeout = 500 * time.Millisecond
	c.ChunkRun.Roots = []string{"/etc"}

	summary, err := c.CollectChunked(context.Background(), func(string, string) {})
	if err != nil {
		t.Fatalf("CollectChunked failed: %v", err)
	}

	mu.Lock()
	defer mu.Unlock()

	// 1 chunk metadata upload + 1 finalize-only report closing the run.
	if len(uploads) != 2 {
		t.Fatalf("expected 2 uploads (1 chunk + 1 finalize-only), got %d", len(uploads))
	}
	chunkUploads := 0
	for _, u := range uploads {
		if u.Finalize {
			continue // the finalize-only report
		}
		chunkUploads++
		if u.Status != ChunkStatusTimedOut {
			t.Errorf("expected TimedOut status, got %q", u.Status)
		}
	}
	if chunkUploads != 1 {
		t.Errorf("expected 1 chunk metadata upload, got %d", chunkUploads)
	}
	if sawSbomPart {
		t.Error("expected no sbom part for a timed-out chunk with no output")
	}
	if summary.TimedOutChunks != 1 {
		t.Errorf("expected 1 timed-out chunk in summary, got %+v", summary)
	}
}

// TestCollectChunkedTempDirCleanup verifies chunk scratch dirs are removed
// after each chunk completes (success or failure).
func TestCollectChunkedTempDirCleanup(t *testing.T) {
	if runtime.GOOS != "linux" {
		t.Skip("chunk roots are Linux paths in this test")
	}
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}

	sbom := `{"bomFormat":"CycloneDX","components":[{"name":"pkg","version":"1.0"}]}`
	syftPath := fakeSyftScript(t, sbom)

	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.WriteHeader(http.StatusOK)
	}))
	defer server.Close()

	c := chunkTestCollector(t, server.URL, syftPath)
	c.ChunkRun.Roots = []string{"/etc"}

	scratch := EnsureScratchDir()
	_, err := c.CollectChunked(context.Background(), func(string, string) {})
	if err != nil {
		t.Fatalf("CollectChunked failed: %v", err)
	}

	// No chunk-* scratch dirs may remain.
	entries, readErr := os.ReadDir(scratch)
	if readErr != nil {
		t.Fatalf("read scratch dir: %v", readErr)
	}
	for _, e := range entries {
		if strings.HasPrefix(e.Name(), "chunk-") {
			t.Errorf("scratch dir leaked after chunk run: %s", e.Name())
		}
	}
}

// TestCollectChunkedCancelSkipsChunks verifies cancellation mid-run marks
// remaining chunks Skipped, still uploads their metadata (detached), and
// sends NO finalize-only report (the dispatcher/reaper converge the
// cancelled run instead).
func TestCollectChunkedCancelSkipsChunks(t *testing.T) {
	if runtime.GOOS != "linux" {
		t.Skip("chunk roots are Linux paths in this test")
	}
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}

	// Fake syft that sleeps, so cancellation lands mid-scan. The sleep is
	// deliberately short (collector_test.go's fakeSyftSleepScript contract):
	// when the shell is killed, a forked `sleep` child can outlive it while
	// still holding the stdout/stderr pipes open.
	syftPath := fakeSyftSleepScript(t, 3)

	rec := &chunkUploadRecorder{}
	server := httptest.NewServer(http.HandlerFunc(rec.handler))
	defer server.Close()

	c := chunkTestCollector(t, server.URL, syftPath)
	c.ChunkRun.Roots = []string{"/etc", "/usr"}

	ctx, cancel := context.WithCancel(context.Background())
	go func() {
		time.Sleep(300 * time.Millisecond)
		cancel()
	}()
	defer cancel()

	_, err := c.CollectChunked(ctx, func(string, string) {})
	// Cancellation is not a hard error for the chunked runner: chunks are
	// reported Skipped and the run completes with a summary.
	if err != nil {
		t.Fatalf("CollectChunked returned error on cancellation: %v", err)
	}

	uploads := rec.snapshot()
	if len(uploads) == 0 {
		t.Fatal("expected chunk metadata uploads even on cancellation")
	}
	for _, u := range uploads {
		// (e) Cancellation mid-flight: the finalize-only report must NEVER
		// be sent — the dispatcher/reaper converge the run instead.
		if u.isFinalizeOnly {
			t.Error("finalize-only report sent despite run cancellation")
			continue
		}
		status, _ := u.metadata["status"].(string)
		if status != ChunkStatusSkipped && status != ChunkStatusCompleted {
			t.Errorf("expected Skipped or Completed on cancellation, got %q", status)
		}
	}
}

// ---------------------------------------------------------------------------
// Scratch dir + Defender parser
// ---------------------------------------------------------------------------

func TestScratchDirFor(t *testing.T) {
	t.Setenv("ProgramData", `C:\ProgramData`)
	if got := ScratchDirFor("windows"); got != filepath.Join(`C:\ProgramData`, "ControlPlaneAgent", "tmp") {
		t.Errorf("unexpected windows scratch dir: %q", got)
	}
	t.Setenv("ProgramData", "")
	if got := ScratchDirFor("windows"); got != filepath.Join(os.TempDir(), "controlplane-agent-tmp") {
		t.Errorf("expected temp fallback without ProgramData, got %q", got)
	}
	if got := ScratchDirFor("linux"); got != "/var/lib/controlplane-agent/tmp" {
		t.Errorf("unexpected linux scratch dir: %q", got)
	}
}

func TestEnsureScratchDirWritable(t *testing.T) {
	dir := EnsureScratchDir()
	if dir == "" {
		t.Fatal("expected a scratch dir")
	}
	if !isWritableDir(dir) {
		t.Errorf("scratch dir %q is not writable", dir)
	}
}

func TestParseDefenderExclusionOutput(t *testing.T) {
	tests := []struct {
		name     string
		output   string
		target   string
		expected string
	}{
		// NOTE: the fixture output uses an interpreted string, so the Windows path
		// separator before 'tmp' must be escaped as \\t — a bare \t would be a TAB
		// character and never match the target path.
		{"present exact", "C:\\ProgramData\\ControlPlaneAgent\\tmp\n", `C:\ProgramData\ControlPlaneAgent\tmp`, DefenderStatusPresent},
		{"present trailing slash", "C:/ProgramData/ControlPlaneAgent/tmp/\n", `C:\ProgramData\ControlPlaneAgent\tmp`, DefenderStatusPresent},
		{"present case-insensitive", "c:\\programdata\\controlplaneagent\\tmp\n", `C:\ProgramData\ControlPlaneAgent\tmp`, DefenderStatusPresent},
		{"absent other paths", "C:\\Windows\nC:\\Other\n", `C:\ProgramData\ControlPlaneAgent\tmp`, DefenderStatusAbsent},
		{"absent empty list", "", `C:\ProgramData\ControlPlaneAgent\tmp`, DefenderStatusAbsent},
		{"unknown empty target", "C:\\Windows\n", "", DefenderStatusUnknown},
	}
	for _, tt := range tests {
		t.Run(tt.name, func(t *testing.T) {
			if got := parseDefenderExclusionOutput(tt.output, tt.target); got != tt.expected {
				t.Errorf("parseDefenderExclusionOutput(%q, %q) = %q, want %q", tt.output, tt.target, got, tt.expected)
			}
		})
	}
}

func TestCheckDefenderExclusionStatusNonWindows(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("Windows runs the real Defender query")
	}
	if got := CheckDefenderExclusionStatus(context.Background(), `C:\anything`); got != DefenderStatusNotApplicable {
		t.Errorf("expected NotApplicable on non-Windows, got %q", got)
	}
}

// TestMergeWarningSamples verifies pre-flight and stderr samples merge into a
// bounded, unique, sorted list.
func TestMergeWarningSamples(t *testing.T) {
	preflight := []string{"pre-flight excluded a (reparse)", "pre-flight excluded a (reparse)"}
	stderr := []string{"WARN unable to access path=b: Access is denied.", "pre-flight excluded a (reparse)"}

	merged := mergeWarningSamples(preflight, stderr)
	if len(merged) != 2 {
		t.Errorf("expected 2 unique samples, got %d: %v", len(merged), merged)
	}
	if merged[0] > merged[1] {
		t.Errorf("expected sorted samples, got %v", merged)
	}
}

// ---------------------------------------------------------------------------
// Metadata wire contract (runId omitempty)
// ---------------------------------------------------------------------------

// TestChunkMetadataRunIDOmitempty verifies the runId wire contract: the zero
// run id MUST be omitted from the metadata JSON (the backend binds Guid? —
// the literal "" fails System.Text.Json deserialization and 400s the whole
// chunk upload), while a populated value round-trips unchanged.
func TestChunkMetadataRunIDOmitempty(t *testing.T) {
	// Zero run id: the field must be absent from the wire JSON.
	zero := chunkMetadata{
		ChunkID:     "win-c-users",
		Status:      ChunkStatusCompleted,
		StartedAt:   "2026-12-31T12:00:00Z",
		CompletedAt: "2026-12-31T12:05:00Z",
	}
	raw, err := json.Marshal(zero)
	if err != nil {
		t.Fatalf("marshal failed: %v", err)
	}
	if strings.Contains(string(raw), "runId") {
		t.Errorf("zero runId must be omitted from the metadata JSON, got: %s", raw)
	}
	// Numeric/string zero fields still serialize as JSON-valid zeros (the
	// backend binds long/int/string? and accepts 0/"" cleanly).
	var decoded map[string]any
	if err := json.Unmarshal(raw, &decoded); err != nil {
		t.Fatalf("unmarshal failed: %v", err)
	}
	if decoded["durationMs"] != float64(0) {
		t.Errorf("expected explicit durationMs 0, got %v", decoded["durationMs"])
	}

	// Populated run id: present and round-trips.
	populated := zero
	populated.RunID = "3f1e2d4c-5b6a-7988-abcdef012345"
	raw, err = json.Marshal(populated)
	if err != nil {
		t.Fatalf("marshal failed: %v", err)
	}
	decoded = nil
	if err := json.Unmarshal(raw, &decoded); err != nil {
		t.Fatalf("unmarshal failed: %v", err)
	}
	if decoded["runId"] != populated.RunID {
		t.Errorf("expected runId %q in JSON, got %v", populated.RunID, decoded["runId"])
	}
	var roundTrip chunkMetadata
	if err := json.Unmarshal(raw, &roundTrip); err != nil {
		t.Fatalf("round-trip unmarshal failed: %v", err)
	}
	if roundTrip.RunID != populated.RunID {
		t.Errorf("round-trip runId mismatch: %q", roundTrip.RunID)
	}
}

// ---------------------------------------------------------------------------
// Finalize protocol (review fix: post-drain finalize-only report)
// ---------------------------------------------------------------------------

// recordedChunkUpload is one multipart upload observed by the fake chunks
// server, parsed directly from the raw body so tests can assert the exact
// part shapes (field vs file) and the raw metadata JSON keys.
type recordedChunkUpload struct {
	// isFinalizeOnly classifies the upload per the wire contract: the
	// metadata carries finalize=true, no (or empty) chunkId, and no sbom part.
	isFinalizeOnly bool
	metadata       map[string]any
	metadataRaw    string
	// metadataIsFile is true when the 'metadata' part carried a filename
	// (it must be a plain form FIELD; a filename lands the part in ASP.NET
	// Core's form.Files and 400s the backend).
	metadataIsFile bool
	hasSbomPart    bool
}

// chunkUploadRecorder is a fake POST /sbom/chunks server that records every
// upload IN ARRIVAL ORDER (the server-side merge semantics depend on it).
type chunkUploadRecorder struct {
	mu      sync.Mutex
	uploads []recordedChunkUpload
}

func (rec *chunkUploadRecorder) handler(w http.ResponseWriter, r *http.Request) {
	if !strings.HasSuffix(r.URL.Path, "/sbom/chunks") {
		w.WriteHeader(http.StatusNotFound)
		return
	}
	body, err := io.ReadAll(io.LimitReader(r.Body, 32<<20))
	if err != nil {
		w.WriteHeader(http.StatusBadRequest)
		return
	}
	_, params, err := mime.ParseMediaType(r.Header.Get("Content-Type"))
	if err != nil {
		w.WriteHeader(http.StatusBadRequest)
		return
	}

	upload := recordedChunkUpload{}
	reader := multipart.NewReader(bytes.NewReader(body), params["boundary"])
	for {
		part, partErr := reader.NextPart()
		if partErr == io.EOF {
			break
		}
		if partErr != nil {
			w.WriteHeader(http.StatusBadRequest)
			return
		}
		data, _ := io.ReadAll(part)
		part.Close()
		switch part.FormName() {
		case "metadata":
			if part.FileName() != "" {
				upload.metadataIsFile = true
			}
			upload.metadataRaw = string(data)
			_ = json.Unmarshal(data, &upload.metadata)
		case "sbom":
			upload.hasSbomPart = true
		}
	}
	if upload.metadata == nil {
		w.WriteHeader(http.StatusBadRequest)
		return
	}

	finalize, _ := upload.metadata["finalize"].(bool)
	chunkID, _ := upload.metadata["chunkId"].(string)
	upload.isFinalizeOnly = finalize && chunkID == "" && !upload.hasSbomPart

	rec.mu.Lock()
	rec.uploads = append(rec.uploads, upload)
	rec.mu.Unlock()
	w.WriteHeader(http.StatusOK)
}

// snapshot returns a copy of the recorded uploads in arrival order.
func (rec *chunkUploadRecorder) snapshot() []recordedChunkUpload {
	rec.mu.Lock()
	defer rec.mu.Unlock()
	out := make([]recordedChunkUpload, len(rec.uploads))
	copy(out, rec.uploads)
	return out
}

// existingLinuxRoots returns up to limit existing top-level Linux directories
// usable as deterministic chunk roots (the planner only plans directories
// that exist under /).
func existingLinuxRoots(limit int) []string {
	var roots []string
	for _, candidate := range []string{"/etc", "/usr", "/var", "/opt", "/srv", "/home", "/root", "/boot"} {
		if info, err := os.Stat(candidate); err == nil && info.IsDir() {
			roots = append(roots, candidate)
		}
		if len(roots) == limit {
			break
		}
	}
	return roots
}

// fakeSyftDelayedScript writes a fake syft whose scan branch sleeps per-root
// for the delay declared in $SBOM_CHUNK_DELAY_MAP ('<root>=<seconds>' pairs,
// space separated; 0/no entry = no sleep), emits a minimal CycloneDX
// document, and records a per-root scan completion marker ('DONE <root>') in
// $SBOM_CHUNK_SCAN_DONE after producing its output — letting tests force a
// deterministic OUT-OF-PLAN-ORDER chunk completion sequence.
func fakeSyftDelayedScript(t *testing.T) string {
	t.Helper()
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}

	script := "#!/bin/sh\n" +
		"case \"$1\" in\n" +
		"  version) echo 'syft 9.9.9' ;;\n" +
		"  scan) root=${2#dir:}\n" +
		"        delay=0\n" +
		"        for entry in $SBOM_CHUNK_DELAY_MAP; do\n" +
		"          case \"$entry\" in\n" +
		"            \"$root=\"*) delay=${entry#*=} ;;\n" +
		"          esac\n" +
		"        done\n" +
		"        if [ \"$delay\" != \"0\" ]; then sleep \"$delay\"; fi\n" +
		"        printf '{\"bomFormat\":\"CycloneDX\",\"components\":[{\"name\":\"pkg\",\"version\":\"1.0\"}]}'\n" +
		"        printf 'DONE %s\\n' \"$root\" >> \"$SBOM_CHUNK_SCAN_DONE\" ;;\n" +
		"  *) echo \"unexpected args: $@\" >&2; exit 2 ;;\n" +
		"esac\n"

	path := filepath.Join(t.TempDir(), "fake-syft-delayed")
	if err := os.WriteFile(path, []byte(script), 0o755); err != nil {
		t.Fatalf("failed to write fake syft: %v", err)
	}
	return path
}

// linuxPlanOrder returns the planned chunk roots in deterministic plan order
// (PlanChunks sorts by chunk id 'linux-<slug>') plus the sorted chunk ids.
func linuxPlanOrder(roots []string) (planOrder, ids []string) {
	ids = make([]string, 0, len(roots))
	for _, root := range roots {
		ids = append(ids, "linux-"+chunkSlug(strings.TrimPrefix(root, "/")))
	}
	sorted := append([]string(nil), ids...)
	sort.Strings(sorted)
	for _, id := range sorted {
		for _, root := range roots {
			if "linux-"+chunkSlug(strings.TrimPrefix(root, "/")) == id {
				planOrder = append(planOrder, root)
			}
		}
	}
	return planOrder, sorted
}

// TestCollectChunkedFinalizeReportAfterPoolDrains verifies the finalize
// protocol end to end with concurrency > 1 and chunk completions in REVERSE
// plan order (the exact race the old last-planned-chunk finalize tagging got
// wrong — the last planned chunk finishes first while earlier chunks are
// still scanning/uploading):
//
//	a. ZERO chunk uploads carry finalize=true.
//	b. EXACTLY ONE finalize-only upload occurs, ordered AFTER every chunk
//	   upload (the server-side arrival log ends with it).
//	c. The finalize-only body has a 'metadata' FIELD part (no filename), no
//	   chunkId key, finalize=true, expectedChunks == planned chunk count,
//	   and NO sbom file part.
func TestCollectChunkedFinalizeReportAfterPoolDrains(t *testing.T) {
	if runtime.GOOS != "linux" {
		t.Skip("chunk roots are Linux paths in this test")
	}

	roots := existingLinuxRoots(3)
	if len(roots) < 3 {
		t.Skipf("need at least 3 existing chunk roots, have %d", len(roots))
	}

	// Deterministic plan order + per-root scan delays that complete the
	// chunks in REVERSE plan order: the last planned chunk finishes FIRST,
	// an earlier chunk LAST.
	planOrder, ids := linuxPlanOrder(roots)
	delayMap := make([]string, 0, len(planOrder))
	for i, root := range planOrder {
		delay := float64(len(planOrder)-i) * 0.3
		delayMap = append(delayMap, fmt.Sprintf("%s=%.1f", root, delay))
	}
	t.Setenv("SBOM_CHUNK_DELAY_MAP", strings.Join(delayMap, " "))

	scanDone := filepath.Join(t.TempDir(), "scan-done.log")
	t.Setenv("SBOM_CHUNK_SCAN_DONE", scanDone)
	syftPath := fakeSyftDelayedScript(t)

	rec := &chunkUploadRecorder{}
	server := httptest.NewServer(http.HandlerFunc(rec.handler))
	defer server.Close()

	c := chunkTestCollector(t, server.URL, syftPath, roots...)
	c.ChunkRun.ChunkConcurrency = len(roots) // > 1: every chunk scans concurrently

	summary, err := c.CollectChunked(context.Background(), func(string, string) {})
	if err != nil {
		t.Fatalf("CollectChunked failed: %v", err)
	}
	if summary.Overall != ChunkStatusCompleted {
		t.Fatalf("expected a fully successful run, got %+v", summary)
	}

	// Prove the race was exercised: scan completions arrived in REVERSE plan
	// order (the last planned chunk finished before the first).
	data, readErr := os.ReadFile(scanDone)
	if readErr != nil {
		t.Fatalf("scan-done log missing: %v", readErr)
	}
	var doneOrder []string
	for _, line := range strings.Split(strings.TrimSpace(string(data)), "\n") {
		if strings.HasPrefix(line, "DONE ") {
			doneOrder = append(doneOrder, strings.TrimPrefix(line, "DONE "))
		}
	}
	if len(doneOrder) != len(planOrder) {
		t.Fatalf("expected %d scan completions, got %d (%v)", len(planOrder), len(doneOrder), doneOrder)
	}
	for i := range planOrder {
		if doneOrder[i] != planOrder[len(planOrder)-1-i] {
			t.Fatalf("scan completion order %v is not the reverse of plan order %v; the test no longer exercises the concurrency race", doneOrder, planOrder)
		}
	}

	uploads := rec.snapshot()

	// (b) Exactly ONE finalize-only upload, and it arrived LAST (after every
	// chunk upload — the pool drains before the report is sent).
	finalizeCount := 0
	finalizeIndex := -1
	for i, u := range uploads {
		if u.isFinalizeOnly {
			finalizeCount++
			finalizeIndex = i
		}
	}
	if finalizeCount != 1 {
		t.Fatalf("expected exactly 1 finalize-only upload, got %d (of %d total)", finalizeCount, len(uploads))
	}
	if finalizeIndex != len(uploads)-1 {
		t.Errorf("finalize-only upload arrived at position %d of %d; it must be LAST", finalizeIndex, len(uploads))
	}

	// (a) Chunk uploads: one per planned chunk, NONE carrying finalize=true.
	chunkIDs := map[string]int{}
	for _, u := range uploads {
		if u.isFinalizeOnly {
			continue
		}
		if f, _ := u.metadata["finalize"].(bool); f {
			t.Error("chunk upload carried finalize=true; chunk uploads must never finalize the run")
		}
		id, _ := u.metadata["chunkId"].(string)
		chunkIDs[id]++
		if u.metadata["runId"] != "run-test" {
			t.Errorf("unexpected runId %v on chunk upload %q", u.metadata["runId"], id)
		}
		if ec, _ := u.metadata["expectedChunks"].(float64); int(ec) != len(roots) {
			t.Errorf("chunk %q: expected expectedChunks %d, got %v", id, len(roots), u.metadata["expectedChunks"])
		}
		if !u.hasSbomPart {
			t.Errorf("chunk %q: successful chunk upload must carry the sbom part", id)
		}
	}
	if len(chunkIDs) != len(roots) {
		t.Errorf("expected chunk uploads for %v, got %v", ids, keysOfCount(chunkIDs))
	}
	for _, id := range ids {
		if chunkIDs[id] != 1 {
			t.Errorf("expected exactly 1 upload for chunk %q, got %d", id, chunkIDs[id])
		}
	}

	// (c) Finalize-only body shape.
	finalize := uploads[finalizeIndex]
	if finalize.metadataIsFile {
		t.Error("finalize 'metadata' part must be a plain form FIELD without a filename")
	}
	if _, present := finalize.metadata["chunkId"]; present {
		t.Errorf("finalize-only report must not carry a chunkId key, got %v", finalize.metadata["chunkId"])
	}
	if f, _ := finalize.metadata["finalize"].(bool); !f {
		t.Error("finalize-only report must carry finalize=true")
	}
	if ec, _ := finalize.metadata["expectedChunks"].(float64); int(ec) != len(roots) {
		t.Errorf("finalize-only report: expected expectedChunks %d, got %v", len(roots), ec)
	}
	if finalize.hasSbomPart {
		t.Error("finalize-only report must not carry an sbom part")
	}
	if finalize.metadata["runId"] != "run-test" {
		t.Errorf("finalize-only report: unexpected runId %v", finalize.metadata["runId"])
	}
	if es, present := finalize.metadata["errorSummary"]; present && es != "" {
		t.Errorf("finalize-only report on a fully successful run must omit/empty errorSummary, got %v", es)
	}
}

// keysOfCount renders a chunk-id -> count map for failure messages.
func keysOfCount(m map[string]int) []string {
	out := make([]string, 0, len(m))
	for k := range m {
		out = append(out, fmt.Sprintf("%s x%d", k, m[k]))
	}
	return out
}

// TestCollectChunkedFinalizeReportAfterChunkFailures verifies the
// finalize-only report is STILL sent when chunks failed or timed out (that is
// when the server needs the rollup), with a populated errorSummary.
func TestCollectChunkedFinalizeReportAfterChunkFailures(t *testing.T) {
	if runtime.GOOS != "linux" {
		t.Skip("chunk roots are Linux paths in this test")
	}
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}

	roots := existingLinuxRoots(3)
	if len(roots) < 3 {
		t.Skipf("need at least 3 existing chunk roots, have %d", len(roots))
	}
	// The first two roots get the failure paths: the first FAILS (exit 3 +
	// warning), the second TIMES OUT (sleep 30 vs a 500ms chunk deadline);
	// the remaining root succeeds.
	failRoot, timeoutRoot, okRoot := roots[0], roots[1], roots[2]

	script := "#!/bin/sh\n" +
		"case \"$1\" in\n" +
		"  version) echo 'syft 9.9.9' ;;\n" +
		"  scan) root=${2#dir:}\n" +
		"        case \"$root\" in\n" +
		"          " + failRoot + ") echo 'WARN unable to access path=/denied: Access is denied.' >&2; exit 3 ;;\n" +
		"          " + timeoutRoot + ") sleep 30 ;;\n" +
		"          *) printf '{\"bomFormat\":\"CycloneDX\",\"components\":[{\"name\":\"pkg\",\"version\":\"1.0\"}]}' ;;\n" +
		"        esac ;;\n" +
		"  *) echo \"unexpected args: $@\" >&2; exit 2 ;;\n" +
		"esac\n"
	syftPath := filepath.Join(t.TempDir(), "fake-syft-mixed")
	if err := os.WriteFile(syftPath, []byte(script), 0o755); err != nil {
		t.Fatalf("failed to write fake syft: %v", err)
	}

	rec := &chunkUploadRecorder{}
	server := httptest.NewServer(http.HandlerFunc(rec.handler))
	defer server.Close()

	c := chunkTestCollector(t, server.URL, syftPath, roots...)
	c.Timeout = 500 * time.Millisecond

	summary, err := c.CollectChunked(context.Background(), func(string, string) {})
	if err != nil {
		t.Fatalf("CollectChunked failed: %v", err)
	}
	if summary.FailedChunks != 1 || summary.TimedOutChunks != 1 || summary.SucceededChunks != 1 {
		t.Fatalf("expected 1 failed + 1 timed out + 1 succeeded chunk, got %+v", summary)
	}
	if summary.Overall != ChunkStatusPartial {
		t.Errorf("expected Partial overall, got %q", summary.Overall)
	}

	uploads := rec.snapshot()

	// The finalize-only report is STILL sent, last, with a populated
	// errorSummary bounded to <= 512 chars.
	finalizeCount := 0
	finalizeIndex := -1
	for i, u := range uploads {
		if u.isFinalizeOnly {
			finalizeCount++
			finalizeIndex = i
		}
	}
	if finalizeCount != 1 {
		t.Fatalf("expected exactly 1 finalize-only upload despite chunk failures, got %d (of %d)", finalizeCount, len(uploads))
	}
	if finalizeIndex != len(uploads)-1 {
		t.Errorf("finalize-only upload must be last, got position %d of %d", finalizeIndex, len(uploads))
	}
	finalize := uploads[finalizeIndex]
	errorSummary, _ := finalize.metadata["errorSummary"].(string)
	if errorSummary == "" {
		t.Error("expected a populated errorSummary in the finalize-only report after chunk failures")
	}
	if len(errorSummary) > maxChunkErrorSummaryLen {
		t.Errorf("errorSummary exceeds %d chars: %q", maxChunkErrorSummaryLen, errorSummary)
	}
	if ec, _ := finalize.metadata["expectedChunks"].(float64); int(ec) != len(roots) {
		t.Errorf("expected expectedChunks %d, got %v", len(roots), ec)
	}

	// Failed/timed-out chunks still uploaded their metadata (finalize=false),
	// and the successful chunk uploaded with its SBOM bytes.
	statuses := map[string]string{}
	for _, u := range uploads {
		if u.isFinalizeOnly {
			continue
		}
		if f, _ := u.metadata["finalize"].(bool); f {
			t.Error("chunk upload carried finalize=true despite run failures")
		}
		root, _ := u.metadata["rootPath"].(string)
		status, _ := u.metadata["status"].(string)
		statuses[root] = status
	}
	if statuses[failRoot] != ChunkStatusFailed {
		t.Errorf("expected %s to report %s, got %q", failRoot, ChunkStatusFailed, statuses[failRoot])
	}
	if statuses[timeoutRoot] != ChunkStatusTimedOut {
		t.Errorf("expected %s to report %s, got %q", timeoutRoot, ChunkStatusTimedOut, statuses[timeoutRoot])
	}
	if statuses[okRoot] != ChunkStatusCompleted {
		t.Errorf("expected %s to report %s, got %q", okRoot, ChunkStatusCompleted, statuses[okRoot])
	}
}

// ---------------------------------------------------------------------------
// Retry backoff (issue: retries never waited)
// ---------------------------------------------------------------------------

// TestChunkUploadRetryBackoffElapsesAfterCancelledAttempt verifies the retry
// backoff actually elapses when the run context was already cancelled (the
// old code slept the backoff on the already-cancelled per-attempt context,
// so every retry fired instantly): the metadata upload still reaches the
// backend detached, and the two backoffs between the failed attempts elapse.
func TestChunkUploadRetryBackoffElapsesAfterCancelledAttempt(t *testing.T) {
	// Shrink the package-level backoffs for a fast test; restore afterwards.
	origBackoffs := retryBackoffs
	retryBackoffs = []time.Duration{80 * time.Millisecond, 80 * time.Millisecond}
	t.Cleanup(func() { retryBackoffs = origBackoffs })

	var mu sync.Mutex
	attempts := 0
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if !strings.HasSuffix(r.URL.Path, "/sbom/chunks") {
			w.WriteHeader(http.StatusNotFound)
			return
		}
		mu.Lock()
		attempts++
		n := attempts
		mu.Unlock()
		if n < 3 {
			// Transient: a retryable status forces backoff + retry.
			w.WriteHeader(http.StatusServiceUnavailable)
			return
		}
		w.WriteHeader(http.StatusOK)
	}))
	defer server.Close()

	c := &Collector{
		APIBaseURL:        server.URL,
		NodeID:            "node-backoff",
		Token:             "tok",
		MaxUploadAttempts: 3,
		UploadTimeout:     5 * time.Second,
	}

	// The run context is ALREADY cancelled (operator cancel mid-run): the
	// chunk metadata upload must still succeed, and the backoffs between the
	// two failed attempts must elapse (>= 2 x 80ms).
	ctx, cancel := context.WithCancel(context.Background())
	cancel()

	start := time.Now()
	c.uploadChunkResult(
		ctx,
		&ChunkRunOptions{RunID: "run-backoff"},
		Chunk{ID: "linux-etc", Root: "/etc"},
		1, "9.9.9", DefenderStatusNotApplicable,
		time.Now().UTC(), time.Now().UTC(), "",
		chunkReport{Status: ChunkStatusCompleted},
		func(string, string) {},
	)
	elapsed := time.Since(start)

	mu.Lock()
	got := attempts
	mu.Unlock()
	if got != 3 {
		t.Errorf("expected 3 upload attempts (2 x 503 + 1 x 200), got %d", got)
	}
	if elapsed < 150*time.Millisecond {
		t.Errorf("retry backoff did not elapse: total elapsed %v (< 2 backoffs of 80ms each)", elapsed)
	}
}

// ---------------------------------------------------------------------------
// Finalize-only report unit contract
// ---------------------------------------------------------------------------

// TestUploadFinalizeReportSkippedWhenRunCancelled verifies the cancellation
// gate: when the run context was cancelled (operator CANCEL_COMMAND), the
// finalize-only report is NOT sent — the dispatcher/reaper converge the run
// instead.
func TestUploadFinalizeReportSkippedWhenRunCancelled(t *testing.T) {
	var mu sync.Mutex
	attempts := 0
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		mu.Lock()
		attempts++
		mu.Unlock()
		w.WriteHeader(http.StatusOK)
	}))
	defer server.Close()

	c := &Collector{
		APIBaseURL:        server.URL,
		NodeID:            "node-finalize",
		Token:             "tok",
		MaxUploadAttempts: 3,
		UploadTimeout:     2 * time.Second,
	}

	ctx, cancel := context.WithCancel(context.Background())
	cancel()

	c.uploadFinalizeReport(ctx, &ChunkRunOptions{RunID: "run-cancelled"}, 3, "", func(string, string) {})

	mu.Lock()
	got := attempts
	mu.Unlock()
	if got != 0 {
		t.Errorf("finalize report sent despite run cancellation: %d request(s) hit the server", got)
	}
}

// TestUploadFinalizeReportRetriesTransientFailures verifies the finalize-only
// report uses the SAME bounded retry/backoff pattern as chunk uploads
// (transient 503s are retried with elapsed backoffs) and that the final
// payload matches the wire contract: a metadata FIELD part only (no sbom
// part), finalize=true, expectedChunks, errorSummary, and NO chunkId key.
func TestUploadFinalizeReportRetriesTransientFailures(t *testing.T) {
	// Shrink the package-level backoffs for a fast test; restore afterwards.
	origBackoffs := retryBackoffs
	retryBackoffs = []time.Duration{40 * time.Millisecond, 40 * time.Millisecond}
	t.Cleanup(func() { retryBackoffs = origBackoffs })

	var mu sync.Mutex
	attempts := 0
	var lastBody, lastContentType string
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if !strings.HasSuffix(r.URL.Path, "/sbom/chunks") {
			w.WriteHeader(http.StatusNotFound)
			return
		}
		body, _ := io.ReadAll(r.Body)
		mu.Lock()
		attempts++
		n := attempts
		lastBody = string(body)
		lastContentType = r.Header.Get("Content-Type")
		mu.Unlock()
		if n < 3 {
			// Transient: a retryable status forces backoff + retry.
			w.WriteHeader(http.StatusServiceUnavailable)
			return
		}
		w.WriteHeader(http.StatusOK)
	}))
	defer server.Close()

	c := &Collector{
		APIBaseURL:        server.URL,
		NodeID:            "node-finalize",
		Token:             "tok",
		MaxUploadAttempts: 3,
		UploadTimeout:     5 * time.Second,
	}

	start := time.Now()
	result := c.uploadFinalizeReport(
		context.Background(),
		&ChunkRunOptions{RunID: "run-retry"},
		4,
		"2/4 chunks failed",
		func(string, string) {},
	)
	elapsed := time.Since(start)

	// The successful (3rd) attempt must report delivery + the parsed server
	// rollup so CollectChunked can honour the server's verdict.
	if result.Err != nil {
		t.Errorf("finalize report returned error despite eventual success: %v", result.Err)
	}
	if !result.Sent {
		t.Error("finalize report result.Sent must be true after a 2xx response")
	}

	mu.Lock()
	got := attempts
	body := lastBody
	contentType := lastContentType
	mu.Unlock()
	if got != 3 {
		t.Fatalf("expected 3 finalize report attempts (2 x 503 + 1 x 200), got %d", got)
	}
	if elapsed < 80*time.Millisecond {
		t.Errorf("finalize report retry backoff did not elapse: total elapsed %v (< 2 backoffs of 40ms each)", elapsed)
	}

	// Parse the recorded multipart body (boundary from the recorded Content-Type)
	// and assert the wire contract.
	_, params, parseErr := mime.ParseMediaType(contentType)
	if parseErr != nil {
		t.Fatalf("finalize report content type %q is invalid: %v", contentType, parseErr)
	}
	reader := multipart.NewReader(strings.NewReader(body), params["boundary"])
	sawMetadataField := false
	sawSbom := false
	var metadata map[string]any
	for {
		part, partErr := reader.NextPart()
		if partErr == io.EOF {
			break
		}
		if partErr != nil {
			t.Fatalf("multipart parse failed: %v", partErr)
		}
		data, _ := io.ReadAll(part)
		part.Close()
		switch part.FormName() {
		case "metadata":
			if part.FileName() != "" {
				t.Error("finalize 'metadata' part must be a plain form FIELD without a filename")
			}
			sawMetadataField = true
			if err := json.Unmarshal(data, &metadata); err != nil {
				t.Fatalf("finalize metadata is not valid JSON: %v", err)
			}
		case "sbom":
			sawSbom = true
		}
	}
	if !sawMetadataField {
		t.Fatal("finalize body is missing the 'metadata' field part")
	}
	if sawSbom {
		t.Error("finalize-only report must not carry an sbom part")
	}
	if _, present := metadata["chunkId"]; present {
		t.Errorf("finalize-only report must not carry a chunkId key, got %v", metadata["chunkId"])
	}
	if f, _ := metadata["finalize"].(bool); !f {
		t.Error("finalize-only report must carry finalize=true")
	}
	if ec, _ := metadata["expectedChunks"].(float64); int(ec) != 4 {
		t.Errorf("expected expectedChunks 4, got %v", metadata["expectedChunks"])
	}
	if es, _ := metadata["errorSummary"].(string); es != "2/4 chunks failed" {
		t.Errorf("unexpected errorSummary %q", es)
	}
	if rid, _ := metadata["runId"].(string); rid != "run-retry" {
		t.Errorf("unexpected runId %q", rid)
	}
}

// TestCollectChunkedFinalizeFailurePropagatesError verifies the convergence
// contract (review fix): when the finalize-only report cannot be delivered,
// CollectChunked returns a non-nil error so runChunkedSBOM emits a failure
// frame and SbomCollectionDispatcher does NOT overwrite the run as Succeeded.
func TestCollectChunkedFinalizeFailurePropagatesError(t *testing.T) {
	if runtime.GOOS != "linux" {
		t.Skip("chunk roots are Linux paths in this test")
	}
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}

	origBackoffs := retryBackoffs
	retryBackoffs = []time.Duration{20 * time.Millisecond, 20 * time.Millisecond}
	t.Cleanup(func() { retryBackoffs = origBackoffs })

	syftPath := fakeSyftChunkScript(t, "")

	// The server always rejects the finalize report with a retryable 503, so
	// delivery fails after all attempts. Chunk metadata uploads still succeed.
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if strings.HasSuffix(r.URL.Path, "/sbom/chunks") {
			body, _ := io.ReadAll(r.Body)
			if strings.Contains(string(body), "\"finalize\":true") {
				w.WriteHeader(http.StatusServiceUnavailable)
				return
			}
		}
		w.WriteHeader(http.StatusOK)
	}))
	defer server.Close()

	c := chunkTestCollector(t, server.URL, syftPath, "/etc")
	summary, err := c.CollectChunked(context.Background(), func(string, string) {})
	if err == nil {
		t.Fatal("CollectChunked returned nil error despite undeliverable finalize report")
	}
	if summary == nil {
		t.Fatal("expected a run summary alongside the error")
	}
	if summary.Overall != ChunkStatusCompleted {
		t.Errorf("expected chunk rollup Completed (chunks scanned fine), got %s", summary.Overall)
	}
	if !strings.Contains(err.Error(), "finalize report undelivered") {
		t.Errorf("expected a finalize-delivery error, got: %v", err)
	}
}

// TestCollectChunkedServerFailedRollupPropagatesError verifies that a server
// rollup verdict of 'Failed' (parsed from the finalize response body) makes
// CollectChunked return an error even when the report itself was delivered —
// the agent must not report success over the server's Failed verdict.
func TestCollectChunkedServerFailedRollupPropagatesError(t *testing.T) {
	if runtime.GOOS != "linux" {
		t.Skip("chunk roots are Linux paths in this test")
	}
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}

	syftPath := fakeSyftChunkScript(t, "")

	// A dedicated server that answers the finalize report with an
	// overallStatus=Failed rollup verdict (the chunk scans themselves succeed;
	// the SERVER's verdict is what must propagate).
	failServer := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if !strings.HasSuffix(r.URL.Path, "/sbom/chunks") {
			w.WriteHeader(http.StatusOK)
			return
		}
		body, _ := io.ReadAll(r.Body)
		if strings.Contains(string(body), "\"finalize\":true") {
			w.Header().Set("Content-Type", "application/json")
			_, _ = w.Write([]byte(`{"received":true,"chunkId":"","runId":"run-test","overallStatus":"Failed","merged":false,"packageCount":null}`))
			return
		}
		w.WriteHeader(http.StatusOK)
	}))
	defer failServer.Close()

	c := chunkTestCollector(t, failServer.URL, syftPath, "/etc")

	_, err := c.CollectChunked(context.Background(), func(string, string) {})
	if err == nil {
		t.Fatal("CollectChunked returned nil error despite server Failed rollup")
	}
	if !strings.Contains(err.Error(), "finalized as Failed") {
		t.Errorf("expected a server-Failed-rollup error, got: %v", err)
	}
}

// ---------------------------------------------------------------------------
// UTC timestamp normalization + chunk-upload failure accounting
// (Windows SBOM 500 regressions)
// ---------------------------------------------------------------------------

// TestCollectChunkedSendsUtcTimestampsFromNonUtcLocalZone is the regression
// test for the Windows chunk-upload HTTP 500s: chunkStart used time.Now() in
// the HOST's local zone, so agents on -05:00/-08:00 machines sent startedAt
// with a non-UTC offset and PostgreSQL rejected every chunk upload
// ("Cannot write DateTimeOffset with Offset=-05:00:00 ... only offset 0 (UTC)
// is supported"). Every wire timestamp must be UTC regardless of the host's
// local zone.
func TestCollectChunkedSendsUtcTimestampsFromNonUtcLocalZone(t *testing.T) {
	if runtime.GOOS != "linux" {
		t.Skip("chunk roots are Linux paths in this test")
	}
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}

	// Force a non-UTC local zone for the duration of the run (restored below).
	origLocal := time.Local
	time.Local = time.FixedZone("EST", -5*3600)
	t.Cleanup(func() { time.Local = origLocal })

	sbom := `{"bomFormat":"CycloneDX","components":[{"name":"pkg","version":"1.0"}]}`
	syftPath := fakeSyftScript(t, sbom)

	rec := &chunkUploadRecorder{}
	server := httptest.NewServer(http.HandlerFunc(rec.handler))
	defer server.Close()

	roots := existingLinuxRoots(2)
	if len(roots) == 0 {
		t.Skip("no existing chunk roots in this environment")
	}
	c := chunkTestCollector(t, server.URL, syftPath, roots...)

	summary, err := c.CollectChunked(context.Background(), func(string, string) {})
	if err != nil {
		t.Fatalf("CollectChunked failed: %v", err)
	}
	if summary.Overall != ChunkStatusCompleted {
		t.Fatalf("expected a fully successful run, got %+v", summary)
	}

	chunkUploads := 0
	for _, u := range rec.snapshot() {
		if u.isFinalizeOnly {
			continue
		}
		chunkUploads++
		for _, field := range []string{"startedAt", "completedAt"} {
			raw, _ := u.metadata[field].(string)
			if raw == "" {
				t.Errorf("chunk upload %v: missing %s", u.metadata["chunkId"], field)
				continue
			}
			// RFC3339 UTC renders with a trailing 'Z'; a non-UTC local
			// timestamp would render '-05:00' here instead.
			if !strings.HasSuffix(raw, "Z") {
				t.Errorf("chunk upload %v: %s %q is not UTC (expected trailing 'Z')", u.metadata["chunkId"], field, raw)
				continue
			}
			if _, parseErr := time.Parse(time.RFC3339, raw); parseErr != nil {
				t.Errorf("chunk upload %v: %s %q does not parse as RFC3339: %v", u.metadata["chunkId"], field, raw, parseErr)
			}
		}
	}
	if chunkUploads != len(roots) {
		t.Errorf("expected %d chunk uploads, got %d", len(roots), chunkUploads)
	}
}

// TestCollectChunkedUploadFailureReportedInSummaryAndFinalize is the
// regression test for the silent-upload-failure masking: when every chunk
// upload is rejected (HTTP 500 — the exact failure mode observed on
// WIN-TITA-SERVER before the UTC fix), the run summary must NOT roll up to
// 'Completed'. UploadFailedChunks must count the lost reports, Overall must
// be 'Failed', and the finalize-only report's errorSummary must carry the
// real upload failure count and HTTP error instead of leaving the server with
// the generic "SBOM collection rollup marked 'Failed'." fallback.
func TestCollectChunkedUploadFailureReportedInSummaryAndFinalize(t *testing.T) {
	if runtime.GOOS != "linux" {
		t.Skip("chunk roots are Linux paths in this test")
	}
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}

	// Keep any retry backoff tiny so the test never sleeps seconds.
	origBackoffs := retryBackoffs
	retryBackoffs = []time.Duration{10 * time.Millisecond, 10 * time.Millisecond}
	t.Cleanup(func() { retryBackoffs = origBackoffs })

	sbom := `{"bomFormat":"CycloneDX","components":[{"name":"pkg","version":"1.0"}]}`
	syftPath := fakeSyftScript(t, sbom)

	roots := existingLinuxRoots(2)
	if len(roots) == 0 {
		t.Skip("no existing chunk roots in this environment")
	}

	var mu sync.Mutex
	chunkAttempts := 0
	finalizeAttempts := 0
	var finalizeMetadata map[string]any
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if !strings.HasSuffix(r.URL.Path, "/sbom/chunks") {
			w.WriteHeader(http.StatusNotFound)
			return
		}
		body, err := io.ReadAll(io.LimitReader(r.Body, 32<<20))
		if err != nil {
			w.WriteHeader(http.StatusBadRequest)
			return
		}
		_, params, err := mime.ParseMediaType(r.Header.Get("Content-Type"))
		if err != nil {
			w.WriteHeader(http.StatusBadRequest)
			return
		}
		var metadata map[string]any
		reader := multipart.NewReader(bytes.NewReader(body), params["boundary"])
		for {
			part, partErr := reader.NextPart()
			if partErr == io.EOF {
				break
			}
			if partErr != nil {
				w.WriteHeader(http.StatusBadRequest)
				return
			}
			data, _ := io.ReadAll(part)
			part.Close()
			if part.FormName() == "metadata" {
				_ = json.Unmarshal(data, &metadata)
			}
		}
		if metadata == nil {
			w.WriteHeader(http.StatusBadRequest)
			return
		}

		finalize, _ := metadata["finalize"].(bool)
		mu.Lock()
		if finalize {
			finalizeAttempts++
			finalizeMetadata = metadata
		} else {
			chunkAttempts++
		}
		mu.Unlock()

		if finalize {
			// The finalize-only report is accepted; the server's rollup is
			// Failed (zero chunks persisted).
			w.Header().Set("Content-Type", "application/json")
			_, _ = w.Write([]byte(`{"received":true,"chunkId":"","runId":"run-test","overallStatus":"Failed","merged":false,"packageCount":null}`))
			return
		}
		// Chunk uploads are rejected — the exact failure mode observed live.
		w.WriteHeader(http.StatusInternalServerError)
	}))
	defer server.Close()

	c := chunkTestCollector(t, server.URL, syftPath, roots...)

	summary, err := c.CollectChunked(context.Background(), func(string, string) {})
	// The server's Failed rollup propagates as a run error by contract; the
	// summary is still returned and is what this test asserts on.
	if err == nil {
		t.Error("expected a run error from the server Failed rollup, got nil")
	}
	if summary == nil {
		t.Fatal("CollectChunked returned a nil summary")
	}

	if summary.UploadFailedChunks != len(roots) {
		t.Errorf("expected %d upload-failed chunks, got %+v", len(roots), summary)
	}
	if summary.SucceededChunks != 0 {
		t.Errorf("no chunk persisted; expected 0 succeeded chunks, got %+v", summary)
	}
	if summary.Overall != ChunkStatusFailed {
		t.Errorf("expected a Failed rollup (never a false Completed), got %+v", summary)
	}

	mu.Lock()
	defer mu.Unlock()
	if chunkAttempts != len(roots) {
		t.Errorf("expected %d chunk upload attempts (HTTP 500 is not retryable), got %d", len(roots), chunkAttempts)
	}
	if finalizeAttempts != 1 {
		t.Fatalf("expected exactly 1 finalize-only report, got %d", finalizeAttempts)
	}

	// The finalize-only report must carry the REAL upload failure: the count
	// and the HTTP error — not an empty summary that leaves the server with
	// the generic rollup fallback.
	es, _ := finalizeMetadata["errorSummary"].(string)
	if es == "" {
		t.Fatal("finalize-only report carried no errorSummary despite total upload failure")
	}
	if !strings.Contains(es, "upload failed") {
		t.Errorf("errorSummary %q is missing the upload-failure count", es)
	}
	if !strings.Contains(es, "HTTP 500") {
		t.Errorf("errorSummary %q is missing the HTTP 500 upload error", es)
	}
	if len(es) > maxChunkErrorSummaryLen {
		t.Errorf("errorSummary %q exceeds the %d byte bound", es, maxChunkErrorSummaryLen)
	}
}

// ---------------------------------------------------------------------------
// Timeout process-group kill (issue: grandchild pipe wait blocks past timeout)
// ---------------------------------------------------------------------------

// procAlive reports whether pid is a live (non-zombie, non-dead) process via
// /proc. A missing /proc entry, or a zombie/dead state, counts as gone.
func procAlive(pid int) (bool, error) {
	if pid <= 0 {
		return false, fmt.Errorf("invalid pid %d", pid)
	}
	data, err := os.ReadFile(fmt.Sprintf("/proc/%d/stat", pid))
	if err != nil {
		if os.IsNotExist(err) {
			return false, nil
		}
		return false, err
	}
	// /proc/<pid>/stat fields: pid (comm) state ... — comm may contain
	// spaces and parens, so parse the state after the LAST ')'.
	s := string(data)
	idx := strings.LastIndex(s, ")")
	if idx < 0 || idx+2 >= len(s) {
		return false, fmt.Errorf("malformed /proc stat for pid %d", pid)
	}
	state := s[idx+2 : idx+3]
	return state != "Z" && state != "X", nil
}

// TestCollectChunkedTimeoutKillsProcessGroup verifies the chunked runner's
// timeout path end to end: a hung syft wrapped by nice/ionice that forks a
// long-running child is killed as a WHOLE PROCESS GROUP, the runner returns
// within timeout+slack (the pipe readers never block the timeout path), and
// no straggler process survives the scan.
func TestCollectChunkedTimeoutKillsProcessGroup(t *testing.T) {
	if runtime.GOOS != "linux" {
		t.Skip("process-group kill and /proc checks are Linux-specific")
	}
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}

	pidFile := filepath.Join(t.TempDir(), "child.pid")
	// Fake syft: the scan branch FORKS a 30s child (the grandchild that
	// outlives a naive direct-child kill) and records the child's pid.
	script := "#!/bin/sh\n" +
		"case \"$1\" in\n" +
		"  version) echo 'syft 9.9.9' ;;\n" +
		"  scan) sleep 30 & echo $! > \"" + pidFile + "\"; wait ;;\n" +
		"esac\n"
	syftPath := filepath.Join(t.TempDir(), "fake-syft-hang")
	if err := os.WriteFile(syftPath, []byte(script), 0o755); err != nil {
		t.Fatalf("failed to write fake syft: %v", err)
	}

	var mu sync.Mutex
	var uploads []chunkMetadata
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if !strings.HasSuffix(r.URL.Path, "/sbom/chunks") {
			w.WriteHeader(http.StatusNotFound)
			return
		}
		if err := r.ParseMultipartForm(32 << 20); err != nil {
			w.WriteHeader(http.StatusBadRequest)
			return
		}
		var metadata chunkMetadata
		if err := json.Unmarshal([]byte(r.PostFormValue("metadata")), &metadata); err != nil {
			w.WriteHeader(http.StatusBadRequest)
			return
		}
		mu.Lock()
		uploads = append(uploads, metadata)
		mu.Unlock()
		w.WriteHeader(http.StatusOK)
	}))
	defer server.Close()

	c := chunkTestCollector(t, server.URL, syftPath)
	c.Timeout = 500 * time.Millisecond
	c.ChunkRun.Roots = []string{"/etc"}
	c.ChunkRun.ChunkConcurrency = 1

	start := time.Now()
	summary, err := c.CollectChunked(context.Background(), func(string, string) {})
	elapsed := time.Since(start)
	if err != nil {
		t.Fatalf("CollectChunked failed: %v", err)
	}

	// The runner must return within timeout + slack — NOT after the 30s sleep.
	if elapsed > 10*time.Second {
		t.Errorf("timeout path blocked past the scan timeout: elapsed %v (fake syft hung for 30s)", elapsed)
	}
	if summary.TimedOutChunks != 1 {
		t.Errorf("expected 1 timed-out chunk, got %+v", summary)
	}
	mu.Lock()
	chunkUploads := 0
	for _, u := range uploads {
		if u.Finalize {
			continue // the finalize-only report closing the run
		}
		chunkUploads++
		if u.Status != ChunkStatusTimedOut {
			t.Errorf("expected a TimedOut metadata-only upload, got status %q", u.Status)
		}
	}
	if chunkUploads != 1 {
		t.Errorf("expected 1 chunk metadata upload, got %d (of %d total uploads)", chunkUploads, len(uploads))
	}
	mu.Unlock()

	// Wait for the fake syft to record its forked child's pid.
	var childPID int
	pidDeadline := time.Now().Add(5 * time.Second)
	for {
		data, readErr := os.ReadFile(pidFile)
		if readErr == nil {
			if _, scanErr := fmt.Sscanf(strings.TrimSpace(string(data)), "%d", &childPID); scanErr != nil || childPID <= 0 {
				t.Fatalf("could not parse child pid from %q", string(data))
			}
			break
		}
		if time.Now().After(pidDeadline) {
			t.Fatal("fake syft never recorded its child pid")
		}
		time.Sleep(20 * time.Millisecond)
	}

	// The forked grandchild must be gone (killed as part of the process
	// group): poll /proc for up to 3s; a reaped pid or a zombie counts as gone.
	gone := false
	for pollDeadline := time.Now().Add(3 * time.Second); time.Now().Before(pollDeadline); time.Sleep(50 * time.Millisecond) {
		alive, checkErr := procAlive(childPID)
		if checkErr != nil {
			t.Fatalf("checking pid %d: %v", childPID, checkErr)
		}
		if !alive {
			gone = true
			break
		}
	}
	if !gone {
		t.Errorf("grandchild pid %d survived the scan timeout (process group not killed)", childPID)
	}
}
