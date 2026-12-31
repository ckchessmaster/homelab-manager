package main

import (
	"compress/gzip"
	"context"
	"io"
	"net/http"
	"net/http/httptest"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strconv"
	"strings"
	"sync"
	"testing"
	"time"

	"controlplane-agent/internal/config"
	"controlplane-agent/internal/sbom"
)

// ---------------------------------------------------------------------------
// collect_sbom arg routing (issue: entrypoint unwired)
// ---------------------------------------------------------------------------

// TestBuildSBOMCollectorLegacyPath verifies a plain collect_sbom dispatch
// (no chunking args) builds the legacy monolithic collector: no ChunkRun
// options, the dispatcher timeout and excludes wired, and the API base URL
// derived from the hub URL.
func TestBuildSBOMCollectorLegacyPath(t *testing.T) {
	cfg := &config.Config{
		HubURL: "wss://hub.example.com/agent-hub",
		NodeID: "node-1",
		Token:  "tok",
	}

	args := []string{"--timeout-seconds", "900", "--exclude", "./x/**"}
	collector, opts, chunked := buildSBOMCollector(cfg, args)

	if chunked {
		t.Error("legacy args must not select the chunked path")
	}
	if collector.ChunkRun != nil {
		t.Error("legacy path must not carry ChunkRun options")
	}
	if opts.RunID != "" || opts.SplitUserDirs || opts.IncludeTier1 || len(opts.ChunkIDs) != 0 || len(opts.Roots) != 0 {
		t.Errorf("expected zero-value chunk options for the legacy path, got %+v", opts)
	}
	if collector.Timeout != 900*time.Second {
		t.Errorf("expected timeout 900s, got %v", collector.Timeout)
	}
	if collector.NoDeadline {
		t.Error("positive timeout must keep the wall-clock deadline")
	}
	if collector.APIBaseURL != "https://hub.example.com" {
		t.Errorf("unexpected derived API base URL: %q", collector.APIBaseURL)
	}
	if collector.NodeID != "node-1" || collector.Token != "tok" {
		t.Errorf("unexpected node/token wiring: %+v", collector)
	}
	if len(collector.ExtraExcludes) != 1 || collector.ExtraExcludes[0] != "./x/**" {
		t.Errorf("unexpected extra excludes: %v", collector.ExtraExcludes)
	}
}

// TestBuildSBOMCollectorNoDeadlineOnZeroTimeout verifies '--timeout-seconds 0'
// (the API dispatcher's unlimited-run signal, which drops its own wall-clock
// budget) maps to NoDeadline: cancellation-only contexts, no wall-clock
// timeout on any chunk or the legacy whole-run scan.
func TestBuildSBOMCollectorNoDeadlineOnZeroTimeout(t *testing.T) {
	cfg := &config.Config{HubURL: "ws://localhost:5000/agent-hub", NodeID: "node-1"}

	collector, _, chunked := buildSBOMCollector(cfg, []string{"--timeout-seconds", "0"})
	if !collector.NoDeadline {
		t.Error("--timeout-seconds 0 must disable the wall-clock deadline")
	}
	if collector.Timeout != 0 {
		t.Errorf("expected timeout 0 (unlimited), got %v", collector.Timeout)
	}
	if chunked {
		t.Error("timeout arg alone must not select the chunked path")
	}

	// The '=' spelling behaves identically.
	collector2, _, _ := buildSBOMCollector(cfg, []string{"--timeout-seconds=0"})
	if !collector2.NoDeadline {
		t.Error("--timeout-seconds=0 must disable the wall-clock deadline")
	}
}

// TestBuildSBOMCollectorChunkedPath verifies any chunking arg switches the
// dispatch onto the chunked runner with every option parsed from the
// dispatcher args (run id, concurrency, roots/chunk-id filters,
// split-user-dirs, include-tier1) wired onto the collector.
func TestBuildSBOMCollectorChunkedPath(t *testing.T) {
	cfg := &config.Config{HubURL: "ws://localhost:5000/agent-hub", NodeID: "node-1", Token: "tok"}

	args := []string{
		"--timeout-seconds", "0",
		"--run-id", "run-abc",
		"--chunk-concurrency", "4",
		"--chunk-id", "win-c-program-files",
		"--chunk-id=win-c-users",
		"--root", `C:\Program Files`,
		`--root=C:\Users`,
		"--split-user-dirs",
		"--include-tier1",
		"--exclude", "./x/**",
	}
	collector, opts, chunked := buildSBOMCollector(cfg, args)

	if !chunked {
		t.Fatal("chunking args must select the chunked path")
	}
	if collector.ChunkRun == nil {
		t.Fatal("chunked path must carry ChunkRun options on the collector")
	}
	if opts.RunID != "run-abc" {
		t.Errorf("unexpected run id: %q", opts.RunID)
	}
	if opts.ChunkConcurrency != 4 {
		t.Errorf("unexpected concurrency: %d", opts.ChunkConcurrency)
	}
	if len(opts.ChunkIDs) != 2 || opts.ChunkIDs[0] != "win-c-program-files" || opts.ChunkIDs[1] != "win-c-users" {
		t.Errorf("unexpected chunk ids: %v", opts.ChunkIDs)
	}
	if len(opts.Roots) != 2 || opts.Roots[0] != `C:\Program Files` || opts.Roots[1] != `C:\Users` {
		t.Errorf("unexpected roots: %v", opts.Roots)
	}
	if !opts.SplitUserDirs || !opts.IncludeTier1 {
		t.Errorf("expected split-user-dirs + include-tier1, got %+v", opts)
	}
	if !collector.NoDeadline {
		t.Error("chunked run with --timeout-seconds 0 must have NoDeadline")
	}
	if len(collector.ExtraExcludes) != 1 || collector.ExtraExcludes[0] != "./x/**" {
		t.Errorf("unexpected extra excludes: %v", collector.ExtraExcludes)
	}
}

// TestRunChunkedSBOMCancellationEmitsCancelSentinel verifies the cross-replica
// cancel race guard (review fix): when the run context is cancelled,
// CollectChunked returns (summary, nil) — runChunkedSBOM must STILL emit the
// cancel sentinel ("Process error: SBOM collection cancelled by operator")
// instead of a success frame, so the dispatcher converges to 'Cancelled'
// rather than overwriting a peer replica's persisted cancel with 'Succeeded'.
func TestRunChunkedSBOMCancellationEmitsCancelSentinel(t *testing.T) {
	if runtime.GOOS != "linux" {
		t.Skip("chunk roots are Linux paths in this test")
	}
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}

	// A fake syft that sleeps so cancellation lands mid-scan.
	syftPath := fakeSyftSleepScriptForDispatch(t, 3)

	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.WriteHeader(http.StatusOK)
	}))
	defer server.Close()

	collector := &sbom.Collector{
		APIBaseURL: server.URL,
		NodeID:     "node-cancel",
		Token:      "tok",
		SyftPath:   syftPath,
		Timeout:    30 * time.Second,
		ChunkRun: &sbom.ChunkRunOptions{
			RunID:            "run-cancel-test",
			ChunkConcurrency: 1,
			Roots:            []string{"/etc", "/usr"},
		},
	}

	ctx, cancel := context.WithCancel(context.Background())
	go func() {
		time.Sleep(300 * time.Millisecond)
		cancel()
	}()
	defer cancel()

	var mu sync.Mutex
	var frames []string
	emit := func(streamType, line string) {
		mu.Lock()
		frames = append(frames, streamType+": "+line)
		mu.Unlock()
	}

	runChunkedSBOM(ctx, collector, *collector.ChunkRun, emit)

	mu.Lock()
	defer mu.Unlock()
	sawSentinel := false
	sawSuccess := false
	for _, f := range frames {
		if strings.Contains(f, "cancelled by operator") {
			sawSentinel = true
		}
		if strings.Contains(f, "Process completed successfully") {
			sawSuccess = true
		}
	}
	if !sawSentinel {
		t.Errorf("expected the cancel sentinel frame on cancellation; frames: %v", frames)
	}
	if sawSuccess {
		t.Errorf("success frame emitted despite run cancellation (would overwrite a peer replica's Cancelled): %v", frames)
	}
}

// fakeSyftSleepScriptForDispatch writes a fake syft whose scan branch sleeps
// for the given seconds (cancellation lands mid-scan). Mirrors the
// fakeSyftSleepScript contract in internal/sbom tests.
func fakeSyftSleepScriptForDispatch(t *testing.T, seconds int) string {
	t.Helper()
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}

	script := "#!/bin/sh\n" +
		"case \"$1\" in\n" +
		"  version) echo 'syft 9.9.9' ;;\n" +
		"  scan) sleep " + strconv.Itoa(seconds) + " ;;\n" +
		"  *) echo \"unexpected args: $@\" >&2; exit 2 ;;\n" +
		"esac\n"

	path := filepath.Join(t.TempDir(), "fake-syft-sleep")
	if err := os.WriteFile(path, []byte(script), 0o755); err != nil {
		t.Fatalf("failed to write fake syft: %v", err)
	}
	return path
}

// ---------------------------------------------------------------------------
// Frame emission wiring
// ---------------------------------------------------------------------------

// TestNewFrameEmitterMonotonicSequence verifies the frame emitter stamps
// monotonic sequence ids and the correct envelope fields onto every frame.
func TestNewFrameEmitterMonotonicSequence(t *testing.T) {
	var mu sync.Mutex
	var frames []FrameEnvelope

	cfg := &config.Config{NodeID: "node-9"}
	emit := newFrameEmitter(cfg, "job-1", func(v interface{}) error {
		fe, ok := v.(FrameEnvelope)
		if !ok {
			t.Errorf("expected FrameEnvelope, got %T", v)
			return nil
		}
		mu.Lock()
		frames = append(frames, fe)
		mu.Unlock()
		return nil
	})

	emit("stdout", "one")
	emit("stderr", "two")
	emit("system", "three")

	mu.Lock()
	defer mu.Unlock()
	if len(frames) != 3 {
		t.Fatalf("expected 3 frames, got %d", len(frames))
	}
	for i, fe := range frames {
		if fe.Type != "FRAME" || fe.NodeID != "node-9" {
			t.Errorf("frame %d: unexpected envelope %+v", i, fe)
		}
		if fe.Frame.JobID != "job-1" {
			t.Errorf("frame %d: unexpected job id %q", i, fe.Frame.JobID)
		}
		if fe.Frame.SequenceID != int64(i+1) {
			t.Errorf("frame %d: expected sequence id %d, got %d", i, i+1, fe.Frame.SequenceID)
		}
	}
	streams := []string{frames[0].Frame.StreamType, frames[1].Frame.StreamType, frames[2].Frame.StreamType}
	if streams[0] != "stdout" || streams[1] != "stderr" || streams[2] != "system" {
		t.Errorf("unexpected stream types: %v", streams)
	}
	if frames[0].Frame.LogLine != "one" || frames[2].Frame.LogLine != "three" {
		t.Errorf("unexpected log lines: %q / %q", frames[0].Frame.LogLine, frames[2].Frame.LogLine)
	}
}

// ---------------------------------------------------------------------------
// collect_inventory dispatch (issue: entrypoint unwired)
// ---------------------------------------------------------------------------

// TestRunInventoryCollectionUploadsAndFrames verifies the on-demand
// collect_inventory wiring end to end (minus the WebSocket): the Tier 1
// snapshot is uploaded as gzipped JSON to
// /api/v1/agents/{nodeId}/inventory with the Bearer node token, and the job
// completes with the terminal system frame the backend expects.
func TestRunInventoryCollectionUploadsAndFrames(t *testing.T) {
	var mu sync.Mutex
	var gotPath, gotAuth, gotContentType string
	var gotBody []byte
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		body, _ := io.ReadAll(r.Body)
		mu.Lock()
		gotPath = r.URL.Path
		gotAuth = r.Header.Get("Authorization")
		gotContentType = r.Header.Get("Content-Type")
		gotBody = body
		mu.Unlock()
		w.WriteHeader(http.StatusOK)
	}))
	defer server.Close()

	cfg := &config.Config{
		APIBaseURL: server.URL,
		NodeID:     "node-inv",
		Token:      "tok-inv",
	}

	var framesMu sync.Mutex
	var systemFrames []string
	writeJSON := func(v interface{}) error {
		fe, ok := v.(FrameEnvelope)
		if !ok {
			return nil
		}
		if fe.Frame.StreamType == "system" {
			framesMu.Lock()
			systemFrames = append(systemFrames, fe.Frame.LogLine)
			framesMu.Unlock()
		}
		return nil
	}

	runInventoryCollection(context.Background(), cfg, "job-inv", writeJSON)

	mu.Lock()
	path, auth, contentType, body := gotPath, gotAuth, gotContentType, gotBody
	mu.Unlock()

	if path != "/api/v1/agents/node-inv/inventory" {
		t.Errorf("unexpected inventory upload path: %q", path)
	}
	if auth != "Bearer tok-inv" {
		t.Errorf("unexpected auth header: %q", auth)
	}
	if contentType != "application/gzip" {
		t.Errorf("unexpected content type: %q", contentType)
	}
	zr, err := gzip.NewReader(strings.NewReader(string(body)))
	if err != nil {
		t.Fatalf("inventory upload body is not gzip: %v", err)
	}
	raw, err := io.ReadAll(zr)
	if err != nil {
		t.Fatalf("gzip read failed: %v", err)
	}
	if !strings.Contains(string(raw), `"packages"`) {
		t.Errorf("unexpected inventory payload: %s", string(raw))
	}

	framesMu.Lock()
	defer framesMu.Unlock()
	if len(systemFrames) == 0 {
		t.Fatal("expected a terminal system frame")
	}
	if !strings.Contains(systemFrames[len(systemFrames)-1], "Process completed successfully") {
		t.Errorf("expected a success sentinel frame, got %q", systemFrames[len(systemFrames)-1])
	}
}

// TestRunInventoryCollectionFailureFrames verifies an upload rejection frames
// the failure sentinel (the backend marks the job failed) instead of hanging.
func TestRunInventoryCollectionFailureFrames(t *testing.T) {
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.WriteHeader(http.StatusBadRequest)
	}))
	defer server.Close()

	cfg := &config.Config{
		APIBaseURL: server.URL,
		NodeID:     "node-inv",
		Token:      "tok-inv",
	}

	var framesMu sync.Mutex
	var systemFrames []string
	writeJSON := func(v interface{}) error {
		fe, ok := v.(FrameEnvelope)
		if !ok {
			return nil
		}
		if fe.Frame.StreamType == "system" {
			framesMu.Lock()
			systemFrames = append(systemFrames, fe.Frame.LogLine)
			framesMu.Unlock()
		}
		return nil
	}

	runInventoryCollection(context.Background(), cfg, "job-inv", writeJSON)

	framesMu.Lock()
	defer framesMu.Unlock()
	if len(systemFrames) == 0 {
		t.Fatal("expected a terminal system frame")
	}
	if !strings.Contains(systemFrames[len(systemFrames)-1], "Process error") {
		t.Errorf("expected a failure sentinel frame, got %q", systemFrames[len(systemFrames)-1])
	}
}

// TestInventoryCollectionTimeoutBound verifies the on-demand inventory path
// is bounded (a hung collection cannot wedge the command handler forever).
func TestInventoryCollectionTimeoutBound(t *testing.T) {
	if inventoryCollectionTimeout <= 0 || inventoryCollectionTimeout > 30*time.Minute {
		t.Errorf("unexpected inventory collection timeout: %v", inventoryCollectionTimeout)
	}
	// The compiled-in default cadence is 6 hours.
	if config.DefaultInventoryIntervalHours != 6 {
		t.Errorf("expected default inventory interval 6h, got %d", config.DefaultInventoryIntervalHours)
	}
	// Sanity: the SBOM default timeout constant is still wired for the legacy
	// path comparison in runSBOMCollection.
	if sbom.DefaultTimeout <= 0 {
		t.Error("expected a positive SBOM default timeout")
	}
}
