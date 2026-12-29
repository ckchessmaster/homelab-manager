package sbom

import (
	"bytes"
	"compress/gzip"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/http/httptest"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"sync/atomic"
	"testing"
	"time"
)

func TestDeriveAPIBaseURL(t *testing.T) {
	tests := []struct {
		name     string
		hubURL   string
		expected string
	}{
		{"ws plain", "ws://localhost:5000/agent-hub", "http://localhost:5000"},
		{"wss https", "wss://manage.example.com/agent-hub", "https://manage.example.com"},
		{"wss with port", "wss://manage.example.com:8443/agent-hub", "https://manage.example.com:8443"},
		{"http passthrough", "http://localhost:5000", "http://localhost:5000"},
		{"empty", "", ""},
		{"bad scheme", "ftp://example.com/hub", ""},
	}

	for _, tt := range tests {
		t.Run(tt.name, func(t *testing.T) {
			if got := DeriveAPIBaseURL(tt.hubURL); got != tt.expected {
				t.Errorf("DeriveAPIBaseURL(%q) = %q, want %q", tt.hubURL, got, tt.expected)
			}
		})
	}
}

func TestParseSyftVersion(t *testing.T) {
	tests := []struct {
		name     string
		output   string
		expected string
	}{
		{"legacy banner", "syft 1.4.1\n", "1.4.1"},
		{"yaml banner", "version: 1.1.0\nbuildDate: 2026-01-01\n", "1.1.0"},
		{"no version", "garbage output", ""},
		{"empty", "", ""},
	}

	for _, tt := range tests {
		t.Run(tt.name, func(t *testing.T) {
			if got := ParseSyftVersion(tt.output); got != tt.expected {
				t.Errorf("ParseSyftVersion(%q) = %q, want %q", tt.output, got, tt.expected)
			}
		})
	}
}

func TestSelectExcludesAndSource(t *testing.T) {
	unix := SelectExcludes("linux")
	if len(unix) == 0 {
		t.Fatal("expected unix excludes")
	}
	joined := strings.Join(unix, ",")
	for _, expected := range []string{
		"./proc/**", "./sys/**", "./var/lib/docker/**", "**/.cache/**",
		"./var/lib/lxcfs/**", "./var/lib/vz/**",
	} {
		if !strings.Contains(joined, expected) {
			t.Errorf("expected unix excludes to contain %q", expected)
		}
	}

	win := SelectExcludes("windows")
	if len(win) == 0 {
		t.Fatal("expected windows excludes")
	}
	joinedWin := strings.Join(win, ",")
	for _, expected := range []string{
		// OS tree excluded wholesale (Windows Update tracks OS patches natively).
		"./Windows/**",
		// System/virtual/reparse-point roots and NTFS junction loops.
		`./$Recycle.Bin/**`,
		"./System Volume Information/**",
		"./Recovery/**",
		"./Config.Msi/**",
		"./PerfLogs/**",
		"./Documents and Settings/**",
		"./Users/All Users/**",
		"./Users/Default User/**",
		"./Program Files/WindowsApps/**",
		// Heavy per-user caches.
		"**/AppData/Local/Temp/**",
		"**/AppData/Local/Microsoft/**",
		"**/AppData/Local/Packages/**",
		"**/.cache/**",
	} {
		if !strings.Contains(joinedWin, expected) {
			t.Errorf("expected windows excludes to contain %q", expected)
		}
	}

	t.Setenv("SystemDrive", "C:")
	if SelectSource("linux") != "dir:/" {
		t.Errorf("expected dir:/ for linux, got %q", SelectSource("linux"))
	}
	if SelectSource("windows") == "" {
		t.Error("expected a windows source")
	}
}

// TestSelectSourceWindowsSystemDrive verifies the Windows scan source resolves
// %SystemDrive% instead of hardcoding C:, so hosts installed on another drive
// are scanned correctly (fallback C:\ when the variable is unset).
func TestSelectSourceWindowsSystemDrive(t *testing.T) {
	t.Setenv("SystemDrive", "D:")
	if got := SelectSource("windows"); got != `dir:D:\` {
		t.Errorf("expected dir:D:\\ for SystemDrive=D:, got %q", got)
	}

	t.Setenv("SystemDrive", "E:")
	if got := SelectSource("windows"); got != `dir:E:\` {
		t.Errorf("expected dir:E:\\ for SystemDrive=E:, got %q", got)
	}

	t.Setenv("SystemDrive", "")
	if got := SelectSource("windows"); got != `dir:C:\` {
		t.Errorf("expected dir:C:\\ fallback when SystemDrive is unset, got %q", got)
	}
}

// TestParseScanTimeoutArgs covers the dispatcher-provided '--timeout-seconds'
// arg parsing: both spaced and '=' forms, clamping into [MinScanTimeout,
// MaxScanTimeout], and fallback to DefaultTimeout on malformed input.
func TestParseScanTimeoutArgs(t *testing.T) {
	tests := []struct {
		name     string
		args     []string
		expected time.Duration
	}{
		{"no args falls back to default", nil, DefaultTimeout},
		{"unrelated args fall back to default", []string{"--foo", "bar"}, DefaultTimeout},
		{"spaced form", []string{"--timeout-seconds", "1800"}, 30 * time.Minute},
		{"equals form", []string{"--timeout-seconds=900"}, 15 * time.Minute},
		{"below min clamps", []string{"--timeout-seconds", "10"}, MinScanTimeout},
		{"above max clamps", []string{"--timeout-seconds", "99999"}, MaxScanTimeout},
		{"invalid value falls back to default", []string{"--timeout-seconds", "abc"}, DefaultTimeout},
		{"missing value falls back to default", []string{"--timeout-seconds"}, DefaultTimeout},
		{"non-numeric clamped input falls back to default", []string{"--timeout-seconds=12x"}, DefaultTimeout},
		{"ignores unrelated args around the flag", []string{"--verbose", "--timeout-seconds", "600", "--quiet"}, 10 * time.Minute},
	}

	for _, tt := range tests {
		t.Run(tt.name, func(t *testing.T) {
			if got := ParseScanTimeoutArgs(tt.args); got != tt.expected {
				t.Errorf("ParseScanTimeoutArgs(%v) = %s, want %s", tt.args, got, tt.expected)
			}
		})
	}
}

// TestTailForError verifies short strings pass through unchanged and long
// strings preserve the END (most recent lines) of the diagnostic.
func TestTailForError(t *testing.T) {
	if got := tailForError("short", 512); got != "short" {
		t.Errorf("expected short string unchanged, got %q", got)
	}

	long := strings.Repeat("a", 600) + "TAIL"
	got := tailForError(long, 512)
	if len(got) != 512 {
		t.Errorf("expected 512-byte tail, got %d bytes", len(got))
	}
	if !strings.HasSuffix(got, "TAIL") {
		t.Error("expected tail to preserve the end of the string")
	}
}

// TestSelectExcludesAreSyftResolverValid guards the fleet-wide regression where
// absolute ('/proc/**') and Windows-native ('C:\...', '**\...') --exclude
// patterns were rejected by syft's directory-source resolver validation
// ("invalid exclusion pattern(s)"), aborting every scan with an empty payload.
// syft only accepts root-relative patterns prefixed with './', '*/', or '**/'
// and matches them against slash-normalized paths on every platform.
func TestSelectExcludesAreSyftResolverValid(t *testing.T) {
	for _, goos := range []string{"linux", "windows"} {
		for _, pattern := range SelectExcludes(goos) {
			validPrefix := strings.HasPrefix(pattern, "./") ||
				strings.HasPrefix(pattern, "*/") ||
				strings.HasPrefix(pattern, "**/")
			if !validPrefix {
				t.Errorf("%s: exclude pattern %q must start with './', '*/', or '**/' (syft resolver validation)", goos, pattern)
			}
			if strings.Contains(pattern, `\`) {
				t.Errorf("%s: exclude pattern %q must use forward slashes (syft slash-normalizes paths)", goos, pattern)
			}
			if strings.Contains(pattern, ":") {
				t.Errorf("%s: exclude pattern %q must not contain drive letters/colons (patterns are scan-root relative)", goos, pattern)
			}
		}
	}
}

func TestCollectAndUploadMissingSyft(t *testing.T) {
	c := &Collector{
		APIBaseURL: "http://localhost:1",
		NodeID:     "node-1",
		SyftPath:   filepath.Join(t.TempDir(), "definitely-not-syft"),
	}

	_, err := c.CollectAndUpload(context.Background(), func(string, string) {})
	if err == nil {
		t.Fatal("expected error when syft binary is missing")
	}
	if !strings.Contains(err.Error(), "syft") {
		t.Errorf("expected syft-related error, got: %v", err)
	}
}

func TestCollectAndUploadMissingConfig(t *testing.T) {
	c := &Collector{}
	if _, err := c.CollectAndUpload(context.Background(), func(string, string) {}); err == nil {
		t.Fatal("expected error when API base URL is missing")
	}

	c = &Collector{APIBaseURL: "http://localhost:1"}
	if _, err := c.CollectAndUpload(context.Background(), func(string, string) {}); err == nil {
		t.Fatal("expected error when node id is missing")
	}
}

// fakeSyftScript writes an executable shell script that emulates `syft` for
// integration-style tests (version detection + SBOM emission). Skipped on
// Windows and when a POSIX shell is unavailable.
func fakeSyftScript(t *testing.T, sbomJSON string) string {
	t.Helper()

	if runtime.GOOS == "windows" {
		t.Skip("fake syft script requires a POSIX shell")
	}

	script := "#!/bin/sh\n" +
		"case \"$1\" in\n" +
		"  version) echo 'syft 9.9.9' ;;\n" +
		"  scan) printf '%s' '" + sbomJSON + "' ;;\n" +
		"  *) echo \"unexpected args: $@\" >&2; exit 2 ;;\n" +
		"esac\n"

	dir := t.TempDir()
	path := filepath.Join(dir, "fake-syft")
	if err := os.WriteFile(path, []byte(script), 0o755); err != nil {
		t.Fatalf("failed to write fake syft: %v", err)
	}
	return path
}

func TestCollectAndUploadStreamsGzipToAPI(t *testing.T) {
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}

	sbom := `{"bomFormat":"CycloneDX","specVersion":"1.6","components":[{"type":"library","name":"express","version":"4.19.2"},{"type":"library","name":"lodash","version":"4.17.21"}]}`
	syftPath := fakeSyftScript(t, sbom)

	var receivedBody []byte
	var receivedAuth, receivedSyftVersion, receivedContentType string
	var receivedPath string

	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		receivedPath = r.URL.Path
		receivedAuth = r.Header.Get("Authorization")
		receivedSyftVersion = r.Header.Get("X-Syft-Version")
		receivedContentType = r.Header.Get("Content-Type")
		receivedBody, _ = io.ReadAll(r.Body)

		w.Header().Set("Content-Type", "application/json")
		_ = json.NewEncoder(w).Encode(map[string]any{
			"received":        true,
			"packageCount":    2,
			"compressedBytes": len(receivedBody),
			"sha256":          "abc123",
		})
	}))
	defer server.Close()

	c := &Collector{
		APIBaseURL: server.URL,
		NodeID:     "host-guid-1",
		Token:      "node-token",
		SyftPath:   syftPath,
		Timeout:    30 * time.Second,
	}

	var frames []string
	result, err := c.CollectAndUpload(context.Background(), func(streamType, line string) {
		frames = append(frames, streamType+": "+line)
	})
	if err != nil {
		t.Fatalf("CollectAndUpload failed: %v", err)
	}

	if receivedPath != "/api/v1/agents/host-guid-1/sbom" {
		t.Errorf("unexpected upload path: %q", receivedPath)
	}
	if receivedAuth != "Bearer node-token" {
		t.Errorf("unexpected auth header: %q", receivedAuth)
	}
	if receivedSyftVersion != "9.9.9" {
		t.Errorf("unexpected syft version header: %q", receivedSyftVersion)
	}
	if receivedContentType != "application/gzip" {
		t.Errorf("unexpected content type: %q", receivedContentType)
	}

	// The received body must be valid gzip wrapping the exact SBOM JSON.
	reader, err := gzip.NewReader(strings.NewReader(string(receivedBody)))
	if err != nil {
		t.Fatalf("uploaded body is not valid gzip: %v", err)
	}
	decompressed, err := io.ReadAll(reader)
	if err != nil {
		t.Fatalf("failed to decompress uploaded body: %v", err)
	}
	if string(decompressed) != sbom {
		t.Errorf("decompressed SBOM mismatch:\ngot:  %s\nwant: %s", string(decompressed), sbom)
	}

	if result == nil || result.SyftVersion != "9.9.9" {
		t.Errorf("unexpected result: %+v", result)
	}
	if result.PackageCount != 2 {
		t.Errorf("expected packageCount 2 from receipt, got %d", result.PackageCount)
	}
	if result.UncompressedBytes != int64(len(sbom)) {
		t.Errorf("expected uncompressed bytes %d, got %d", len(sbom), result.UncompressedBytes)
	}
	if result.CompressedBytes <= 0 {
		t.Errorf("expected positive compressed bytes, got %d", result.CompressedBytes)
	}

	joined := strings.Join(frames, "\n")
	if !strings.Contains(joined, "[SBOM] Detected syft 9.9.9") {
		t.Errorf("expected version detection frame, got: %s", joined)
	}
	if !strings.Contains(joined, "Uploaded") {
		t.Errorf("expected upload frame, got: %s", joined)
	}
}

// TestCollectAndUploadSuppressesSyftUpdateCheck verifies the collector sets
// SYFT_CHECK_FOR_APP_UPDATE=false on the syft subprocess so syft never makes
// an outbound "checking if a new version of syft is available" probe (homelab
// hosts have no internet egress and the check only adds latency).
func TestCollectAndUploadSuppressesSyftUpdateCheck(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("fake syft script requires a POSIX shell")
	}
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}

	sbom := `{"bomFormat":"CycloneDX","components":[]}`
	envFile := filepath.Join(t.TempDir(), "syft-env")
	t.Setenv("SBOM_TEST_ENV_FILE", envFile)

	// The scan branch records the observed env value to a marker file before
	// emitting the SBOM, so the test can assert what syft actually saw.
	script := "#!/bin/sh\n" +
		"case \"$1\" in\n" +
		"  version) echo 'syft 9.9.9' ;;\n" +
		"  scan) printf 'SYFT_CHECK_FOR_APP_UPDATE=%s' \"${SYFT_CHECK_FOR_APP_UPDATE:-unset}\" > \"$SBOM_TEST_ENV_FILE\"; printf '%s' '" + sbom + "' ;;\n" +
		"  *) echo \"unexpected args: $@\" >&2; exit 2 ;;\n" +
		"esac\n"

	syftPath := filepath.Join(t.TempDir(), "fake-syft-env")
	if err := os.WriteFile(syftPath, []byte(script), 0o755); err != nil {
		t.Fatalf("failed to write fake syft: %v", err)
	}

	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "application/json")
		_ = json.NewEncoder(w).Encode(map[string]any{"received": true, "packageCount": 0})
	}))
	defer server.Close()

	c := &Collector{
		APIBaseURL: server.URL,
		NodeID:     "host-guid-env",
		Token:      "node-token",
		SyftPath:   syftPath,
		Timeout:    30 * time.Second,
	}

	if _, err := c.CollectAndUpload(context.Background(), func(string, string) {}); err != nil {
		t.Fatalf("CollectAndUpload failed: %v", err)
	}

	data, err := os.ReadFile(envFile)
	if err != nil {
		t.Fatalf("fake syft did not record its environment: %v", err)
	}
	if string(data) != "SYFT_CHECK_FOR_APP_UPDATE=false" {
		t.Errorf("expected SYFT_CHECK_FOR_APP_UPDATE=false in syft env, got %q", string(data))
	}
}

func TestCollectAndUploadAPIErrorPropagates(t *testing.T) {
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}

	sbom := `{"bomFormat":"CycloneDX","components":[]}`
	syftPath := fakeSyftScript(t, sbom)

	var attempts int32
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		atomic.AddInt32(&attempts, 1)
		w.WriteHeader(http.StatusUnauthorized)
		_, _ = w.Write([]byte(`{"message":"Unauthorized: Invalid agent token or node identifier."}`))
	}))
	defer server.Close()

	c := &Collector{
		APIBaseURL: server.URL,
		NodeID:     "host-guid-2",
		Token:      "bad-token",
		SyftPath:   syftPath,
		Timeout:    30 * time.Second,
	}

	_, err := c.CollectAndUpload(context.Background(), func(string, string) {})
	if err == nil {
		t.Fatal("expected upload error to propagate")
	}
	if !strings.Contains(err.Error(), "401") {
		t.Errorf("expected 401 in error, got: %v", err)
	}
	// 401 is a deterministic client error: exactly one attempt, no retries.
	if got := atomic.LoadInt32(&attempts); got != 1 {
		t.Errorf("expected exactly 1 upload attempt for 401, got %d", got)
	}
}

// ---------------------------------------------------------------------------
// Two-phase collector: buffering, Content-Length/GetBody, retries, caps, cancel
// ---------------------------------------------------------------------------

// shrinkRetryBackoffs replaces the inter-attempt upload delays with 1ms so
// retry tests stay fast (tests in a package run sequentially; safe to mutate).
func shrinkRetryBackoffs(t *testing.T) {
	t.Helper()
	orig := retryBackoffs
	retryBackoffs = []time.Duration{time.Millisecond, time.Millisecond}
	t.Cleanup(func() { retryBackoffs = orig })
}

// gzipBytes returns the canonical gzip.NewWriter output for input (deterministic:
// no ModTime/Name headers), letting tests predict the uploaded Content-Length.
func gzipBytes(t *testing.T, input string) []byte {
	t.Helper()
	var buf bytes.Buffer
	gz := gzip.NewWriter(&buf)
	if _, err := gz.Write([]byte(input)); err != nil {
		t.Fatalf("gzip write: %v", err)
	}
	if err := gz.Close(); err != nil {
		t.Fatalf("gzip close: %v", err)
	}
	return buf.Bytes()
}

// sbomTempFileSnapshot lists leftover phase-1 temp files in the system temp dir.
func sbomTempFileSnapshot(t *testing.T) []string {
	t.Helper()
	entries, err := os.ReadDir(os.TempDir())
	if err != nil {
		t.Fatalf("read temp dir: %v", err)
	}
	var names []string
	for _, e := range entries {
		if strings.HasPrefix(e.Name(), "controlplane-sbom-") {
			names = append(names, e.Name())
		}
	}
	return names
}

// fakeSyftSleepScript writes a fake syft whose `scan` branch sleeps (used for
// timeout/cancellation tests). The sleep is deliberately short: when the shell
// is killed, a forked `sleep` child can outlive it while still holding the
// stdout/stderr pipes open, so the test's pipe-join phase waits for it.
// Skipped without a POSIX shell.
func fakeSyftSleepScript(t *testing.T, sleepSeconds int) string {
	t.Helper()
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}

	script := "#!/bin/sh\n" +
		"case \"$1\" in\n" +
		"  version) echo 'syft 9.9.9' ;;\n" +
		"  scan) sleep " + fmt.Sprint(sleepSeconds) + " ;;\n" +
		"  *) echo \"unexpected args: $@\" >&2; exit 2 ;;\n" +
		"esac\n"

	path := filepath.Join(t.TempDir(), "fake-syft-sleep")
	if err := os.WriteFile(path, []byte(script), 0o755); err != nil {
		t.Fatalf("failed to write fake syft: %v", err)
	}
	return path
}

// TestCollectAndUploadSetsContentLengthAndGetBody verifies the two-phase
// invariant: NO upload request starts before syft finishes, and the request
// carries a positive, exact Content-Length (the precondition for http2
// transport-level retries via req.GetBody).
func TestCollectAndUploadSetsContentLengthAndGetBody(t *testing.T) {
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}

	sbom := `{"bomFormat":"CycloneDX","specVersion":"1.6","components":[{"type":"library","name":"express","version":"4.19.2"}]}`

	// The scan branch touches a marker file only AFTER writing the full SBOM to
	// stdout; the upload handler asserts the marker exists when the POST lands.
	// Under the old streaming design the POST opened before syft emitted bytes,
	// so the marker would be missing here.
	markerFile := filepath.Join(t.TempDir(), "scan-done")
	t.Setenv("SBOM_TEST_MARKER", markerFile)

	script := "#!/bin/sh\n" +
		"case \"$1\" in\n" +
		"  version) echo 'syft 9.9.9' ;;\n" +
		"  scan) printf '%s' '" + sbom + "'; touch \"$SBOM_TEST_MARKER\" ;;\n" +
		"  *) echo \"unexpected args: $@\" >&2; exit 2 ;;\n" +
		"esac\n"
	syftPath := filepath.Join(t.TempDir(), "fake-syft-marker")
	if err := os.WriteFile(syftPath, []byte(script), 0o755); err != nil {
		t.Fatalf("failed to write fake syft: %v", err)
	}

	var receivedContentLength int64 = -1
	var receivedBody []byte
	var markerExistedAtUpload bool
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		receivedContentLength = r.ContentLength
		receivedBody, _ = io.ReadAll(r.Body)
		_, statErr := os.Stat(markerFile)
		markerExistedAtUpload = statErr == nil
		w.Header().Set("Content-Type", "application/json")
		_ = json.NewEncoder(w).Encode(map[string]any{"received": true, "packageCount": 1})
	}))
	defer server.Close()

	c := &Collector{
		APIBaseURL: server.URL,
		NodeID:     "host-guid-cl",
		Token:      "node-token",
		SyftPath:   syftPath,
		Timeout:    30 * time.Second,
	}

	if _, err := c.CollectAndUpload(context.Background(), func(string, string) {}); err != nil {
		t.Fatalf("CollectAndUpload failed: %v", err)
	}

	if !markerExistedAtUpload {
		t.Error("upload started before syft finished scanning (streaming regression)")
	}

	expected := gzipBytes(t, sbom)
	if receivedContentLength != int64(len(expected)) {
		t.Errorf("expected Content-Length %d, got %d", len(expected), receivedContentLength)
	}
	if !bytes.Equal(receivedBody, expected) {
		t.Error("uploaded payload does not match the canonical gzip of the SBOM")
	}
}

// TestCollectAndUploadRetriesTransientHTTPStatus verifies 503/502 are retried
// and the identical gzipped payload (re-opened from the temp file via GetBody)
// is sent on every attempt.
func TestCollectAndUploadRetriesTransientHTTPStatus(t *testing.T) {
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}
	shrinkRetryBackoffs(t)

	sbom := `{"bomFormat":"CycloneDX","components":[{"type":"library","name":"x","version":"1.0.0"}]}`
	syftPath := fakeSyftScript(t, sbom)

	var attempts int32
	var bodies []string
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		body, _ := io.ReadAll(r.Body)
		bodies = append(bodies, string(body))
		n := atomic.AddInt32(&attempts, 1)
		switch n {
		case 1:
			w.WriteHeader(http.StatusServiceUnavailable)
			_, _ = w.Write([]byte(`{"message":"upstream unavailable"}`))
		case 2:
			w.WriteHeader(http.StatusBadGateway)
			_, _ = w.Write([]byte(`{"message":"bad gateway"}`))
		default:
			w.Header().Set("Content-Type", "application/json")
			_ = json.NewEncoder(w).Encode(map[string]any{"received": true, "packageCount": 1})
		}
	}))
	defer server.Close()

	c := &Collector{
		APIBaseURL:  server.URL,
		NodeID:      "host-guid-retry",
		Token:       "node-token",
		SyftPath:    syftPath,
		Timeout:     30 * time.Second,
		UploadTimeout: 10 * time.Second,
	}

	result, err := c.CollectAndUpload(context.Background(), func(string, string) {})
	if err != nil {
		t.Fatalf("CollectAndUpload failed after retries: %v", err)
	}
	if got := atomic.LoadInt32(&attempts); got != 3 {
		t.Errorf("expected 3 upload attempts (503, 502, 200), got %d", got)
	}
	if result == nil || result.PackageCount != 1 {
		t.Errorf("unexpected result: %+v", result)
	}
	expected := string(gzipBytes(t, sbom))
	for i, b := range bodies {
		if b != expected {
			t.Errorf("attempt %d payload differs from the canonical gzip", i+1)
		}
	}
}

// TestCollectAndUploadRetriesTransportReset verifies a dropped/reset connection
// (the http2 PROTOCOL_ERROR class) is retried with the buffered payload.
func TestCollectAndUploadRetriesTransportReset(t *testing.T) {
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}
	shrinkRetryBackoffs(t)

	sbom := `{"bomFormat":"CycloneDX","components":[]}`
	syftPath := fakeSyftScript(t, sbom)

	var attempts int32
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		n := atomic.AddInt32(&attempts, 1)
		if n == 1 {
			// Consume the body, then drop the connection without a response —
			// the client sees a transport error mid-exchange.
			_, _ = io.Copy(io.Discard, r.Body)
			hj, ok := w.(http.Hijacker)
			if !ok {
				t.Errorf("response writer does not support hijacking")
				w.WriteHeader(http.StatusInternalServerError)
				return
			}
			conn, _, err := hj.Hijack()
			if err == nil {
				_ = conn.Close()
			}
			return
		}
		w.Header().Set("Content-Type", "application/json")
		_ = json.NewEncoder(w).Encode(map[string]any{"received": true, "packageCount": 3})
	}))
	defer server.Close()

	c := &Collector{
		APIBaseURL:    server.URL,
		NodeID:        "host-guid-reset",
		Token:         "node-token",
		SyftPath:      syftPath,
		Timeout:       30 * time.Second,
		UploadTimeout: 10 * time.Second,
	}

	result, err := c.CollectAndUpload(context.Background(), func(string, string) {})
	if err != nil {
		t.Fatalf("CollectAndUpload failed after transport retry: %v", err)
	}
	if got := atomic.LoadInt32(&attempts); got != 2 {
		t.Errorf("expected 2 upload attempts (reset, 200), got %d", got)
	}
	if result == nil || result.PackageCount != 3 {
		t.Errorf("unexpected result: %+v", result)
	}
}

// TestCollectAndUploadScanTimeoutSkipsUpload verifies the scan timeout reports
// the REAL scan failure and opens no HTTP request at all.
func TestCollectAndUploadScanTimeoutSkipsUpload(t *testing.T) {
	syftPath := fakeSyftSleepScript(t, 3)

	var posts int32
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		atomic.AddInt32(&posts, 1)
		w.WriteHeader(http.StatusOK)
	}))
	defer server.Close()

	before := sbomTempFileSnapshot(t)

	c := &Collector{
		APIBaseURL:  server.URL,
		NodeID:      "host-guid-timeout",
		Token:       "node-token",
		SyftPath:    syftPath,
		Timeout:     500 * time.Millisecond,
		UploadTimeout: 5 * time.Second,
	}

	_, err := c.CollectAndUpload(context.Background(), func(string, string) {})
	if err == nil {
		t.Fatal("expected scan timeout error")
	}
	if !strings.Contains(err.Error(), "timed out") {
		t.Errorf("expected 'timed out' in error, got: %v", err)
	}
	if got := atomic.LoadInt32(&posts); got != 0 {
		t.Errorf("expected 0 upload POSTs on scan timeout, got %d", got)
	}

	after := sbomTempFileSnapshot(t)
	if len(after) != len(before) {
		t.Errorf("temp file leak: before=%v after=%v", before, after)
	}
}

// TestCollectAndUploadCompressedCapSkipsUpload verifies an oversized gzipped
// payload is rejected locally (matching the API's 25 MiB cap) with no upload.
func TestCollectAndUploadCompressedCapSkipsUpload(t *testing.T) {
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}

	// ~120 KB of incompressible-ish JSON (unique names/versions) — far above
	// the 1 KB cap used here but well below the real 25 MiB production cap.
	var sbom strings.Builder
	sbom.WriteString(`{"bomFormat":"CycloneDX","components":[`)
	for i := 0; i < 2000; i++ {
		if i > 0 {
			sbom.WriteByte(',')
		}
		fmt.Fprintf(&sbom, `{"type":"library","name":"pkg-%06d-alpha","version":"1.0.%d"}`, i, i%9973)
	}
	sbom.WriteString("]}")

	script := "#!/bin/sh\n" +
		"case \"$1\" in\n" +
		"  version) echo 'syft 9.9.9' ;;\n" +
		"  scan) cat \"$SBOM_BIG_PAYLOAD\" ;;\n" +
		"  *) echo \"unexpected args: $@\" >&2; exit 2 ;;\n" +
		"esac\n"
	payloadFile := filepath.Join(t.TempDir(), "payload.json")
	if err := os.WriteFile(payloadFile, []byte(sbom.String()), 0o644); err != nil {
		t.Fatalf("failed to write payload: %v", err)
	}
	t.Setenv("SBOM_BIG_PAYLOAD", payloadFile)

	syftPath := filepath.Join(t.TempDir(), "fake-syft-big")
	if err := os.WriteFile(syftPath, []byte(script), 0o755); err != nil {
		t.Fatalf("failed to write fake syft: %v", err)
	}

	var posts int32
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		atomic.AddInt32(&posts, 1)
		w.WriteHeader(http.StatusOK)
	}))
	defer server.Close()

	before := sbomTempFileSnapshot(t)

	c := &Collector{
		APIBaseURL:        server.URL,
		NodeID:            "host-guid-cap",
		Token:             "node-token",
		SyftPath:          syftPath,
		Timeout:           30 * time.Second,
		MaxCompressedBytes: 1024,
	}

	_, err := c.CollectAndUpload(context.Background(), func(string, string) {})
	if err == nil {
		t.Fatal("expected compressed cap error")
	}
	if !strings.Contains(err.Error(), "cap") {
		t.Errorf("expected cap error, got: %v", err)
	}
	if got := atomic.LoadInt32(&posts); got != 0 {
		t.Errorf("expected 0 upload POSTs on cap breach, got %d", got)
	}

	after := sbomTempFileSnapshot(t)
	if len(after) != len(before) {
		t.Errorf("temp file leak: before=%v after=%v", before, after)
	}
}

// TestCollectAndUploadCancelReturnsContextCanceled verifies operator
// cancellation kills syft mid-scan, leaves no temp file behind, opens no HTTP
// request, and surfaces context.Canceled (the agent's cancel sentinel path).
func TestCollectAndUploadCancelReturnsContextCanceled(t *testing.T) {
	syftPath := fakeSyftSleepScript(t, 3)

	var posts int32
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		atomic.AddInt32(&posts, 1)
		w.WriteHeader(http.StatusOK)
	}))
	defer server.Close()

	before := sbomTempFileSnapshot(t)

	ctx, cancel := context.WithCancel(context.Background())
	go func() {
		time.Sleep(200 * time.Millisecond)
		cancel()
	}()
	defer cancel()

	c := &Collector{
		APIBaseURL:    server.URL,
		NodeID:        "host-guid-cancel",
		Token:         "node-token",
		SyftPath:      syftPath,
		Timeout:       60 * time.Second,
		UploadTimeout: 5 * time.Second,
	}

	start := time.Now()
	_, err := c.CollectAndUpload(ctx, func(string, string) {})
	elapsed := time.Since(start)

	if !errors.Is(err, context.Canceled) {
		t.Fatalf("expected context.Canceled, got: %v", err)
	}
	if elapsed > 10*time.Second {
		t.Errorf("cancellation did not kill syft promptly (elapsed %s)", elapsed)
	}
	if got := atomic.LoadInt32(&posts); got != 0 {
		t.Errorf("expected 0 upload POSTs on cancellation, got %d", got)
	}

	after := sbomTempFileSnapshot(t)
	if len(after) != len(before) {
		t.Errorf("temp file leak: before=%v after=%v", before, after)
	}
}
