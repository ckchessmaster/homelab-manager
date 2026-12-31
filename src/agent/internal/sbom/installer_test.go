package sbom

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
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

func TestCanonicalArch(t *testing.T) {
	tests := []struct {
		goos    string
		goarch  string
		want    string
		wantErr bool
	}{
		{"linux", "amd64", "linux-amd64", false},
		{"linux", "arm64", "linux-arm64", false},
		{"windows", "amd64", "windows-amd64", false},
		{"linux", "386", "", true},
		{"darwin", "arm64", "", true},
		{"windows", "arm64", "", true},
	}

	for _, tt := range tests {
		got, err := CanonicalArch(tt.goos, tt.goarch)
		if tt.wantErr {
			if err == nil {
				t.Errorf("CanonicalArch(%q, %q) = %q, want error", tt.goos, tt.goarch, got)
			}
			continue
		}
		if err != nil {
			t.Errorf("CanonicalArch(%q, %q) unexpected error: %v", tt.goos, tt.goarch, err)
			continue
		}
		if got != tt.want {
			t.Errorf("CanonicalArch(%q, %q) = %q, want %q", tt.goos, tt.goarch, got, tt.want)
		}
	}
}

func TestSyftBinaryName(t *testing.T) {
	if SyftBinaryName("windows") != "syft.exe" {
		t.Errorf("expected syft.exe on windows")
	}
	if SyftBinaryName("linux") != "syft" {
		t.Errorf("expected syft on linux")
	}
}

func TestCandidatePathsPrefersSidecar(t *testing.T) {
	exeDir := t.TempDir()
	sidecar := filepath.Join(exeDir, SyftBinaryName(runtime.GOOS))
	if err := os.WriteFile(sidecar, []byte("#!/bin/sh\n"), 0o755); err != nil {
		t.Fatalf("failed to write sidecar: %v", err)
	}

	paths := CandidatePaths(exeDir, runtime.GOOS)
	if len(paths) == 0 {
		t.Fatal("expected candidate paths")
	}
	if paths[0] != sidecar {
		t.Errorf("expected sidecar %q first, got %q", sidecar, paths[0])
	}

	if runtime.GOOS != "windows" {
		found := false
		for _, p := range paths {
			if p == "/usr/local/bin/syft" {
				found = true
			}
		}
		if !found {
			t.Errorf("expected /usr/local/bin/syft fallback in %v", paths)
		}
	}
}

// syftHandler serves the syft companion binary endpoints used by the
// auto-install tests: the raw executable (with X-Syft-Sha256) and the SBOM
// upload receipt. bodySha can be overridden to simulate tampering.
func syftHandler(t *testing.T, body []byte, bodySha string, uploadStatus int) http.HandlerFunc {
	t.Helper()
	return func(w http.ResponseWriter, r *http.Request) {
		switch {
		case r.Method == http.MethodGet && strings.HasPrefix(r.URL.Path, "/api/v1/agents/tools/syft/"):
			sha := bodySha
			if sha == "" {
				sum := sha256.Sum256(body)
				sha = hex.EncodeToString(sum[:])
			}
			w.Header().Set("X-Syft-Version", "9.9.9")
			w.Header().Set("X-Syft-Sha256", sha)
			w.Header().Set("Content-Type", "application/octet-stream")
			_, _ = w.Write(body)
		case r.Method == http.MethodPost && strings.HasSuffix(r.URL.Path, "/sbom"):
			w.Header().Set("Content-Type", "application/json")
			w.WriteHeader(uploadStatus)
			_ = json.NewEncoder(w).Encode(map[string]any{
				"received":     uploadStatus == http.StatusOK,
				"packageCount": 2,
			})
		default:
			w.WriteHeader(http.StatusNotFound)
		}
	}
}

func TestInstallFromAPIHappyPath(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("executable-bit assertions assume a POSIX filesystem")
	}

	fakeSyft := []byte("#!/bin/sh\necho 'syft 9.9.9'\n")
	server := httptest.NewServer(syftHandler(t, fakeSyft, "", http.StatusOK))
	defer server.Close()

	targetDir := t.TempDir()
	var frames []string
	client := &http.Client{Timeout: 10 * time.Second}

	path, err := InstallFromAPI(context.Background(), client, server.URL, "linux-amd64", "tok", targetDir,
		func(streamType, line string) { frames = append(frames, streamType+": "+line) })
	if err != nil {
		t.Fatalf("InstallFromAPI failed: %v", err)
	}

	if filepath.Base(path) != "syft" {
		t.Errorf("expected installed binary named 'syft', got %q", path)
	}
	got, err := os.ReadFile(path)
	if err != nil {
		t.Fatalf("installed binary unreadable: %v", err)
	}
	if string(got) != string(fakeSyft) {
		t.Errorf("installed content mismatch: %q", string(got))
	}

	info, err := os.Stat(path)
	if err != nil {
		t.Fatalf("stat failed: %v", err)
	}
	if info.Mode().Perm() != 0o755 {
		t.Errorf("expected 0755 mode, got %v", info.Mode().Perm())
	}

	joined := strings.Join(frames, "\n")
	if !strings.Contains(joined, "Verified SHA-256 and installed") {
		t.Errorf("expected verification frame, got: %s", joined)
	}

	// No temp files left behind.
	entries, _ := os.ReadDir(targetDir)
	for _, e := range entries {
		if strings.HasPrefix(e.Name(), ".syft-download-") {
			t.Errorf("temp file left behind: %s", e.Name())
		}
	}
}

func TestInstallFromAPIRejectsMissingChecksumHeader(t *testing.T) {
	fakeSyft := []byte("#!/bin/sh\necho 'syft 9.9.9'\n")
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		// Deliberately omit X-Syft-Sha256.
		_, _ = w.Write(fakeSyft)
	}))
	defer server.Close()

	targetDir := t.TempDir()
	_, err := InstallFromAPI(context.Background(), server.Client(), server.URL, "linux-amd64", "", targetDir, nil)
	if err == nil {
		t.Fatal("expected error when X-Syft-Sha256 header is missing")
	}
	if !strings.Contains(err.Error(), "X-Syft-Sha256") {
		t.Errorf("expected header-related error, got: %v", err)
	}
	assertNoTempFiles(t, targetDir)

	// Nothing was installed.
	if _, statErr := os.Stat(filepath.Join(targetDir, "syft")); !os.IsNotExist(statErr) {
		t.Error("expected no binary installed after rejection")
	}
}

func TestInstallFromAPIRejectsChecksumMismatch(t *testing.T) {
	fakeSyft := []byte("#!/bin/sh\necho 'syft 9.9.9'\n")
	wrongSha := strings.Repeat("ab", 32)
	server := httptest.NewServer(syftHandler(t, fakeSyft, wrongSha, http.StatusOK))
	defer server.Close()

	targetDir := t.TempDir()
	_, err := InstallFromAPI(context.Background(), server.Client(), server.URL, "linux-amd64", "", targetDir, nil)
	if err == nil {
		t.Fatal("expected error on SHA-256 mismatch")
	}
	if !strings.Contains(err.Error(), "SHA-256 mismatch") {
		t.Errorf("expected mismatch error, got: %v", err)
	}
	assertNoTempFiles(t, targetDir)
}

func TestInstallFromAPIRejectsHTTPError(t *testing.T) {
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.WriteHeader(http.StatusBadGateway)
		_, _ = w.Write([]byte(`{"message":"upstream download failed"}`))
	}))
	defer server.Close()

	_, err := InstallFromAPI(context.Background(), server.Client(), server.URL, "linux-amd64", "", t.TempDir(), nil)
	if err == nil {
		t.Fatal("expected error on non-200 response")
	}
	if !strings.Contains(err.Error(), "502") {
		t.Errorf("expected 502 in error, got: %v", err)
	}
}

func assertNoTempFiles(t *testing.T, dir string) {
	t.Helper()
	entries, err := os.ReadDir(dir)
	if err != nil {
		t.Fatalf("read dir: %v", err)
	}
	for _, e := range entries {
		if strings.HasPrefix(e.Name(), ".syft-download-") {
			t.Errorf("temp file left behind after rejection: %s", e.Name())
		}
	}
}

// fakeSyftBody returns a POSIX shell script emulating `syft` for auto-install
// integration tests (version detection + SBOM emission).
func fakeSyftBody(sbomJSON string) []byte {
	return []byte("#!/bin/sh\n" +
		"case \"$1\" in\n" +
		"  version) echo 'syft 9.9.9' ;;\n" +
		"  scan) printf '%s' '" + sbomJSON + "' ;;\n" +
		"  *) echo \"unexpected args: $@\" >&2; exit 2 ;;\n" +
		"esac\n")
}

func TestCollectAndUploadAutoInstallsSyftFromAPI(t *testing.T) {
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}

	sbom := `{"bomFormat":"CycloneDX","specVersion":"1.6","components":[{"type":"library","name":"express","version":"4.19.2"}]}`
	body := fakeSyftBody(sbom)

	var uploadPath string
	var uploadedBody []byte
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Method == http.MethodPost && strings.HasSuffix(r.URL.Path, "/sbom") {
			uploadPath = r.URL.Path
			uploadedBody, _ = io.ReadAll(r.Body)
			w.Header().Set("Content-Type", "application/json")
			_ = json.NewEncoder(w).Encode(map[string]any{"received": true, "packageCount": 1})
			return
		}
		syftHandler(t, body, "", http.StatusOK)(w, r)
	}))
	defer server.Close()

	// Isolate PATH so CandidatePaths cannot find a system-installed syft and the
	// auto-install path is exercised deterministically.
	t.Setenv("PATH", t.TempDir())
	if runtime.GOOS != "windows" {
		if _, err := os.Stat("/usr/local/bin/syft"); err == nil {
			t.Skip("/usr/local/bin/syft exists on this host; cannot isolate candidate paths")
		}
	}

	exeDir := t.TempDir()
	c := &Collector{
		APIBaseURL: server.URL,
		NodeID:     "host-guid-auto",
		Token:      "node-token",
		ExeDir:     exeDir,
		Timeout:    60 * time.Second,
	}

	var frames []string
	result, err := c.CollectAndUpload(context.Background(), func(streamType, line string) {
		frames = append(frames, streamType+": "+line)
	})
	if err != nil {
		t.Fatalf("CollectAndUpload failed: %v", err)
	}

	// The companion binary must have been installed as a sidecar.
	installed := filepath.Join(exeDir, SyftBinaryName(runtime.GOOS))
	if _, err := os.Stat(installed); err != nil {
		t.Fatalf("expected syft installed at %s: %v", installed, err)
	}

	if uploadPath != "/api/v1/agents/host-guid-auto/sbom" {
		t.Errorf("unexpected upload path: %q", uploadPath)
	}
	if len(uploadedBody) == 0 {
		t.Error("expected uploaded SBOM body")
	}
	if result == nil || result.SyftVersion != "9.9.9" {
		t.Errorf("unexpected result: %+v", result)
	}

	joined := strings.Join(frames, "\n")
	if !strings.Contains(joined, "downloading linux-amd64 from ControlPlane API") {
		t.Errorf("expected auto-install progress frame, got: %s", joined)
	}
	if !strings.Contains(joined, "Verified SHA-256 and installed") {
		t.Errorf("expected install verification frame, got: %s", joined)
	}
	if !strings.Contains(joined, "Uploaded") {
		t.Errorf("expected upload frame, got: %s", joined)
	}
}

func TestCollectAndUploadSurfacesSyftStderrOnNonZeroExit(t *testing.T) {
	if _, err := exec.LookPath("sh"); err != nil {
		t.Skip("sh not available")
	}

	// Fake syft that fails mid-scan: partial stdout, diagnostic stderr, exit 3.
	failingSyft := []byte("#!/bin/sh\n" +
		"case \"$1\" in\n" +
		"  version) echo 'syft 9.9.9' ;;\n" +
		"  scan) echo 'scan failed: unable to access package database' >&2; exit 3 ;;\n" +
		"esac\n")

	var uploadPosts int32
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Method == http.MethodPost && strings.HasSuffix(r.URL.Path, "/sbom") {
			atomic.AddInt32(&uploadPosts, 1)
			_, _ = io.ReadAll(r.Body)
			w.WriteHeader(http.StatusBadRequest)
			_, _ = w.Write([]byte(`{"message":"SBOM payload is not a valid CycloneDX document."}`))
			return
		}
		w.WriteHeader(http.StatusNotFound)
	}))
	defer server.Close()

	// Write the failing fake syft as the resolved SyftPath directly (no
	// auto-install needed for this assertion).
	fakePath := filepath.Join(t.TempDir(), "fake-syft")
	if err := os.WriteFile(fakePath, failingSyft, 0o755); err != nil {
		t.Fatalf("failed to write fake syft: %v", err)
	}

	c := &Collector{
		APIBaseURL: server.URL,
		NodeID:     "host-guid-stderr",
		SyftPath:   fakePath,
		Timeout:    30 * time.Second,
	}

	_, err := c.CollectAndUpload(context.Background(), func(string, string) {})
	if err == nil {
		t.Fatal("expected error when syft exits non-zero")
	}
	// Two-phase collector: a failed scan never opens an upload request, so the
	// error surfaces the REAL scan outcome (exit status + stderr) instead of a
	// downstream HTTP status from a truncated payload.
	if got := atomic.LoadInt32(&uploadPosts); got != 0 {
		t.Errorf("expected 0 upload POSTs when the scan fails, got %d", got)
	}
	if strings.Contains(err.Error(), "400") {
		t.Errorf("did not expect an upstream HTTP status in error (scan failed before upload), got: %v", err)
	}
	if !strings.Contains(err.Error(), "exit status 3") {
		t.Errorf("expected syft exit status in error (no masking), got: %v", err)
	}
	if !strings.Contains(err.Error(), "unable to access package database") {
		t.Errorf("expected syft stderr in error, got: %v", err)
	}
}
