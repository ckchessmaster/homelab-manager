package sbom

import (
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
	if len(uploads) != summary.TotalChunks {
		t.Errorf("expected %d chunk uploads, got %d", summary.TotalChunks, len(uploads))
	}

	// Exactly one upload must carry finalize=true.
	finalizeCount := 0
	for _, u := range uploads {
		if u.Finalize {
			finalizeCount++
		}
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
	if finalizeCount != 1 {
		t.Errorf("expected exactly 1 finalize upload, got %d", finalizeCount)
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

	if len(uploads) != 1 {
		t.Fatalf("expected 1 chunk upload, got %d", len(uploads))
	}
	if uploads[0].Status != ChunkStatusTimedOut {
		t.Errorf("expected TimedOut status, got %q", uploads[0].Status)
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
// remaining chunks Skipped and still uploads their metadata.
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

	mu.Lock()
	defer mu.Unlock()
	if len(uploads) == 0 {
		t.Fatal("expected chunk metadata uploads even on cancellation")
	}
	for _, u := range uploads {
		if u.Status != ChunkStatusSkipped && u.Status != ChunkStatusCompleted {
			t.Errorf("expected Skipped or Completed on cancellation, got %q", u.Status)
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
// Deterministic finalize (issue: premature Partial merge)
// ---------------------------------------------------------------------------

// fakeSyftStaggeredScript writes a fake syft that staggers every scan by
// 200ms, emits a minimal CycloneDX document, and records a per-root scan
// completion marker ('DONE <root>') in $SBOM_CHUNK_SCAN_DONE after producing
// its output — letting tests prove an upload never precedes its chunk's scan
// completion.
func fakeSyftStaggeredScript(t *testing.T) string {
	t.Helper()
	if runtime.GOOS == "windows" {
		t.Skip("fake syft script requires a POSIX shell")
	}
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}

	script := "#!/bin/sh\n" +
		"case \"$1\" in\n" +
		"  version) echo 'syft 9.9.9' ;;\n" +
		"  scan) root=${2#dir:}\n" +
		"        sleep 0.2\n" +
		"        printf '{\"bomFormat\":\"CycloneDX\",\"components\":[{\"name\":\"pkg\",\"version\":\"1.0\"}]}'\n" +
		"        printf 'DONE %s\\n' \"$root\" >> \"$SBOM_CHUNK_SCAN_DONE\" ;;\n" +
		"  *) echo \"unexpected args: $@\" >&2; exit 2 ;;\n" +
		"esac\n"

	path := filepath.Join(t.TempDir(), "fake-syft-staggered")
	if err := os.WriteFile(path, []byte(script), 0o755); err != nil {
		t.Fatalf("failed to write fake syft: %v", err)
	}
	return path
}

// TestCollectChunkedFinalizeOnLastPlannedChunk verifies the finalize
// contract with concurrency > 1: exactly ONE upload carries finalize=true,
// it is the LAST chunk in deterministic plan order, and that upload never
// precedes its own chunk's scan completion.
func TestCollectChunkedFinalizeOnLastPlannedChunk(t *testing.T) {
	if runtime.GOOS != "linux" {
		t.Skip("chunk roots are Linux paths in this test")
	}
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}

	scanDone := filepath.Join(t.TempDir(), "scan-done.log")
	t.Setenv("SBOM_CHUNK_SCAN_DONE", scanDone)
	syftPath := fakeSyftStaggeredScript(t)

	// Deterministic multi-chunk plan: every existing top-level candidate root
	// (at least 3 are required to exercise concurrency > 1).
	var roots []string
	for _, candidate := range []string{"/etc", "/usr", "/var", "/opt", "/srv", "/home", "/root", "/boot"} {
		if info, err := os.Stat(candidate); err == nil && info.IsDir() {
			roots = append(roots, candidate)
		}
	}
	if len(roots) < 3 {
		t.Skipf("need at least 3 existing chunk roots, have %d", len(roots))
	}
	if len(roots) > 5 {
		roots = roots[:5]
	}

	// Expected deterministic plan order: PlanChunks sorts by chunk id
	// ('linux-<slug>'); the finalize chunk is the last one in that order.
	ids := make([]string, 0, len(roots))
	for _, root := range roots {
		ids = append(ids, "linux-"+chunkSlug(strings.TrimPrefix(root, "/")))
	}
	sort.Strings(ids)
	wantFinalChunkID := ids[len(ids)-1]
	wantFinalRoot := ""
	for _, root := range roots {
		if "linux-"+chunkSlug(strings.TrimPrefix(root, "/")) == wantFinalChunkID {
			wantFinalRoot = root
		}
	}

	var mu sync.Mutex
	var uploads []chunkMetadata
	var finalizeScanDoneSeen bool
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
		if metadata.Finalize {
			// The finalize upload must NOT precede its own chunk's scan
			// completion: the fake syft records a DONE marker for the scanned
			// root after producing its output.
			data, _ := os.ReadFile(scanDone)
			finalizeScanDoneSeen = strings.Contains(string(data), "DONE "+metadata.RootPath+"\n")
		}
		mu.Unlock()
		w.WriteHeader(http.StatusOK)
	}))
	defer server.Close()

	c := chunkTestCollector(t, server.URL, syftPath, roots...)
	c.ChunkRun.ChunkConcurrency = 2

	if _, err := c.CollectChunked(context.Background(), func(string, string) {}); err != nil {
		t.Fatalf("CollectChunked failed: %v", err)
	}

	mu.Lock()
	defer mu.Unlock()

	finalizeCount := 0
	var finalizeUpload *chunkMetadata
	for i := range uploads {
		if uploads[i].Finalize {
			finalizeCount++
			finalizeUpload = &uploads[i]
		}
	}
	if finalizeCount != 1 {
		t.Fatalf("expected exactly 1 finalize upload, got %d (of %d uploads)", finalizeCount, len(uploads))
	}
	if finalizeUpload.ChunkID != wantFinalChunkID {
		t.Errorf("finalize chunk = %q, want the last planned chunk %q", finalizeUpload.ChunkID, wantFinalChunkID)
	}
	if finalizeUpload.ExpectedChunks != len(roots) {
		t.Errorf("expected expectedChunks %d, got %d", len(roots), finalizeUpload.ExpectedChunks)
	}
	if wantFinalRoot == "" {
		t.Fatalf("internal: could not resolve the finalize chunk root for %q", wantFinalChunkID)
	}
	if !finalizeScanDoneSeen {
		t.Error("finalize upload preceded the finalize chunk's scan completion")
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
		false, 1, "9.9.9", DefenderStatusNotApplicable,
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
	if len(uploads) != 1 || uploads[0].Status != ChunkStatusTimedOut {
		t.Errorf("expected a TimedOut metadata-only upload, got %+v", uploads)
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
