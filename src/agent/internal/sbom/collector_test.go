package sbom

import (
	"compress/gzip"
	"context"
	"encoding/json"
	"io"
	"net/http"
	"net/http/httptest"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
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
	for _, expected := range []string{"./proc/**", "./sys/**", "./var/lib/docker/**", "**/.cache/**"} {
		if !strings.Contains(joined, expected) {
			t.Errorf("expected unix excludes to contain %q", expected)
		}
	}

	win := SelectExcludes("windows")
	if len(win) == 0 {
		t.Fatal("expected windows excludes")
	}
	if !strings.Contains(strings.Join(win, ","), "WinSxS") {
		t.Error("expected windows excludes to contain WinSxS")
	}

	if SelectSource("linux") != "dir:/" {
		t.Errorf("expected dir:/ for linux, got %q", SelectSource("linux"))
	}
	if SelectSource("windows") == "" {
		t.Error("expected a windows source")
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

func TestCollectAndUploadAPIErrorPropagates(t *testing.T) {
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}

	sbom := `{"bomFormat":"CycloneDX","components":[]}`
	syftPath := fakeSyftScript(t, sbom)

	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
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
}
