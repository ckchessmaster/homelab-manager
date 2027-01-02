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
	"sync"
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
		// LXC container rootfses: complete foreign OS trees (their own dpkg
		// databases produced phantom Debian 12 findings on the Debian 13
		// proxmox host).
		"./var/lib/lxc/**",
		// Whole kubelet tree (pods + CSI plugin globalmounts) and custom data
		// roots (kube-host-02 keeps containerd/kubelet/Longhorn under /data).
		"./var/lib/kubelet/**",
		"./data/kubelet/**",
		"./data/containerd/**",
		"./data/docker/**",
		"./data/longhorn/**",
		"./data/replicas/**",
		"./var/lib/longhorn/**",
		"**/kubelet/pods/**",
		"**/kubelet/plugins/**",
	} {
		if !strings.Contains(joined, expected) {
			t.Errorf("expected unix excludes to contain %q", expected)
		}
	}
	// The narrower pods-only kubelet pattern was replaced by the whole tree.
	if strings.Contains(joined, "./var/lib/kubelet/pods/**") {
		t.Error("expected the kubelet exclude to cover the whole tree, not just pods/")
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
		// AgentMesh (restricted ACLs + large session clones/runner/tools) and
		// bulk non-software workstation directories.
		"./AgentMesh/**",
		"./GitLab-Runner/**",
		"./OneDriveTemp/**",
		"**/OneDrive/**",
		"./$Windows.~WS/**",
		"./SQL2022/**",
		"./XboxGames/**",
		"./SWSetup/**",
		"./ProgramData/Docker/**",
		"./ProgramData/containerd/**",
		// Heavy per-user caches.
		"**/AppData/Local/Temp/**",
		"**/AppData/Local/Microsoft/**",
		"**/AppData/Local/Packages/**",
		"**/.cache/**",
		// Heavy package caches, virtual disk images, game libraries, and
		// personal media/doc trees that stall syft indexing on Windows.
		"**/node_modules/**",
		"**/.nuget/**",
		"**/.cargo/**",
		"**/.m2/**",
		"**/.gradle/**",
		"**/.git/**",
		"**/SteamLibrary/**",
		"**/Program Files (x86)/Steam/**",
		"**/*.vhdx",
		"**/*.vmdk",
		"**/*.iso",
		"**/AppData/Roaming/**",
		"**/Users/*/Downloads/**",
		"**/Users/*/Documents/**",
		"**/Users/*/Videos/**",
		"**/Users/*/Pictures/**",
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
// arg parsing: both spaced and '=' forms, NO upper clamp (chunked scans
// accept any positive budget), 0 meaning 'no deadline', and fallback to
// DefaultTimeout on negative/malformed input.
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
		// Chunked SBOM v1: positive values are accepted verbatim (no 120m cap),
		// 0 means 'no deadline' (parent cancellation only), negatives fall back.
		{"zero means no deadline", []string{"--timeout-seconds", "0"}, 0},
		{"zero equals form means no deadline", []string{"--timeout-seconds=0"}, 0},
		{"above old 120m max preserved without clamping", []string{"--timeout-seconds", "99999"}, 99999 * time.Second},
		{"above 120h preserved without clamping", []string{"--timeout-seconds", "500000"}, 500000 * time.Second},
		{"small positive value preserved", []string{"--timeout-seconds", "10"}, 10 * time.Second},
		{"negative falls back to default", []string{"--timeout-seconds", "-5"}, DefaultTimeout},
		{"invalid value falls back to default", []string{"--timeout-seconds", "abc"}, DefaultTimeout},
		{"missing value falls back to default", []string{"--timeout-seconds"}, DefaultTimeout},
		{"non-numeric input falls back to default", []string{"--timeout-seconds=12x"}, DefaultTimeout},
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

// TestTailForErrorLineAlignment verifies the tail skips a PARTIAL leading line
// (advancing past the first newline within the tail) so diagnostics never begin
// with a truncated word — the frozen-tail screenshots showed fragments like
// "ount/sessions/..." and "emini: Access is denied.".
func TestTailForErrorLineAlignment(t *testing.T) {
	// Partial leading line + a complete line after the newline: keep the
	// complete line only.
	s := strings.Repeat("y", 200) + "\nTAIL-LINE\n"
	if got := tailForError(s, 30); got != "TAIL-LINE\n" {
		t.Errorf("expected line-aligned tail %q, got %q", "TAIL-LINE\n", got)
	}

	// No newline inside the tail: the raw bounded slice is kept as-is.
	s2 := strings.Repeat("z", 200) + "END"
	if got := tailForError(s2, 10); got != "zzzzzzzEND" {
		t.Errorf("expected raw tail without newline alignment, got %q", got)
	}

	// Tail already ends on a complete line (trailing newline): unchanged.
	s3 := strings.Repeat("q", 100) + "LAST\n"
	if got := tailForError(s3, 10); got != "qqqqqLAST\n" {
		t.Errorf("expected complete-line tail unchanged, got %q", got)
	}
}

// TestTailBuffer verifies the fixed-capacity ring buffer that replaces the old
// bounded LimitReader stderr drain: Write always consumes everything (the
// io.Copy pipe-drain contract that prevents the syft stderr deadlock) and the
// buffer retains the MOST RECENT capacity bytes across wrapping writes.
func TestTailBuffer(t *testing.T) {
	const capacity = 4096

	// Single write larger than capacity: retains its final capacity bytes and
	// reports full consumption.
	tb := newTailBuffer(capacity)
	big := make([]byte, capacity*2+7)
	for i := range big {
		big[i] = byte('A' + i%26)
	}
	n, err := tb.Write(big)
	if n != len(big) || err != nil {
		t.Fatalf("Write(big) = (%d, %v), want (%d, nil)", n, err, len(big))
	}
	if want := string(big[len(big)-capacity:]); tb.String() != want {
		t.Error("oversized write did not retain the final capacity bytes")
	}

	// Continuous small writes past capacity wrap the ring and drop the oldest.
	tb2 := newTailBuffer(64)
	payload := []byte("0123456789")
	var all []byte
	for i := 0; i < 100; i++ {
		n, err := tb2.Write(payload)
		if n != len(payload) || err != nil {
			t.Fatalf("Write #%d = (%d, %v), want full consumption", i, n, err)
		}
		all = append(all, payload...)
	}
	if want := string(all[len(all)-64:]); tb2.String() != want {
		t.Errorf("ring tail mismatch:\ngot:  %q\nwant: %q", tb2.String(), want)
	}

	// Writes straddling the ring boundary stay in write order.
	tb3 := newTailBuffer(16)
	if _, err := tb3.Write([]byte("0123456789abcde")); err != nil {
		t.Fatalf("first write: %v", err)
	}
	if _, err := tb3.Write([]byte("XYZ")); err != nil {
		t.Fatalf("wrapping write: %v", err)
	}
	if got, want := tb3.String(), "23456789abcdeXYZ"; got != want {
		t.Errorf("wrapped tail = %q, want %q", got, want)
	}

	// Empty writes are no-ops.
	tb4 := newTailBuffer(8)
	if n, err := tb4.Write(nil); n != 0 || err != nil {
		t.Errorf("Write(nil) = (%d, %v), want (0, nil)", n, err)
	}
	if tb4.String() != "" {
		t.Errorf("expected empty buffer, got %q", tb4.String())
	}
}

// TestParseExcludeArgs covers the dispatcher-provided '--exclude' arg parsing:
// spaced and '=' forms, repeatable flags interleaved with other args, blank
// values skipped, and no --exclude args at all (older dispatchers).
func TestParseExcludeArgs(t *testing.T) {
	tests := []struct {
		name     string
		args     []string
		expected []string
	}{
		{"no args", nil, nil},
		{"timeout only", []string{"--timeout-seconds", "900"}, nil},
		{"spaced form", []string{"--exclude", "./data/custom/**"}, []string{"./data/custom/**"}},
		{"equals form", []string{"--exclude=./data/custom/**"}, []string{"./data/custom/**"}},
		{
			"repeatable mixed with timeout",
			[]string{"--timeout-seconds", "900", "--exclude", "./a/**", "--exclude=b/**"},
			[]string{"./a/**", "b/**"},
		},
		// The spaced form consumes the next token as its value: a blank value
		// is skipped (not treated as a pattern), and a LATER valid --exclude
		// still parses.
		{"blank value skipped", []string{"--exclude", "./ok/**", "--exclude", "   "}, []string{"./ok/**"}},
		{"trailing flag without value", []string{"--exclude"}, nil},
	}

	for _, tt := range tests {
		t.Run(tt.name, func(t *testing.T) {
			got := ParseExcludeArgs(tt.args)
			if len(got) != len(tt.expected) {
				t.Fatalf("ParseExcludeArgs(%v) = %v, want %v", tt.args, got, tt.expected)
			}
			for i := range got {
				if got[i] != tt.expected[i] {
					t.Errorf("ParseExcludeArgs(%v)[%d] = %q, want %q", tt.args, i, got[i], tt.expected[i])
				}
			}
		})
	}
}

// TestValidateExcludePattern covers normalization (trim + backslash conversion)
// and the syft resolver rejections (absolute paths, drive letters, control
// characters, missing './', '*/', '**/' prefix).
func TestValidateExcludePattern(t *testing.T) {
	// Normalization: trimmed + backslashes converted to forward slashes.
	if got, err := ValidateExcludePattern(`  .\data\custom\**  `); err != nil || got != "./data/custom/**" {
		t.Errorf("ValidateExcludePattern(backslash form) = (%q, %v), want (./data/custom/**, nil)", got, err)
	}

	// Valid prefixes pass through unchanged.
	for _, p := range []string{"./a/**", "*/tmp/**", "**/node_modules/**"} {
		if got, err := ValidateExcludePattern(p); err != nil || got != p {
			t.Errorf("ValidateExcludePattern(%q) = (%q, %v), want unchanged", p, got, err)
		}
	}

	invalid := []string{
		"",            // empty
		"   ",         // blank after trim
		"/proc/**",    // absolute (syft rejects with "invalid exclusion pattern(s)")
		`C:\foo\**`,   // drive letter -> colon after normalization
		"./a\x00b/**", // embedded NUL control character
		"var/lib/**",  // missing required './', '*/', '**/' prefix
	}
	for _, p := range invalid {
		if _, err := ValidateExcludePattern(p); err == nil {
			t.Errorf("expected %q to be rejected", p)
		}
	}
}

// TestMergedExcludes verifies the merge pipeline: static per-OS excludes first,
// then validated operator extras, duplicates dropped, and invalid patterns
// warned via a stderr frame WITHOUT aborting the scan.
func TestMergedExcludes(t *testing.T) {
	static := SelectExcludes(runtime.GOOS)
	dupCandidate := static[0] // already in the static list (same OS in-test)

	c := &Collector{
		ExtraExcludes: []string{
			dupCandidate,       // duplicate of a static entry: dropped
			"./data/custom/**", // new valid pattern: appended once
			"/absolute/**",     // invalid: warned + skipped
		},
	}

	var frames []string
	merged := c.mergedExcludes(func(streamType, line string) {
		frames = append(frames, streamType+": "+line)
	})

	// Static excludes come first, in order.
	for i, pattern := range static {
		if i >= len(merged) || merged[i] != pattern {
			t.Fatalf("merged excludes do not start with the static list at %d: %v", i, merged)
		}
	}

	// Duplicates appear exactly once; valid extras are appended after statics.
	dupCount := 0
	customCount := 0
	for _, m := range merged {
		if m == dupCandidate {
			dupCount++
		}
		if m == "./data/custom/**" {
			customCount++
		}
	}
	if dupCount != 1 {
		t.Errorf("expected %q exactly once in merged excludes, got %d occurrences", dupCandidate, dupCount)
	}
	if customCount != 1 {
		t.Errorf("expected valid extra exactly once, got %d occurrences", customCount)
	}

	// Invalid pattern: warned on stderr, never added.
	joined := strings.Join(frames, "\n")
	if !strings.Contains(joined, "stderr:") || !strings.Contains(joined, "/absolute/**") {
		t.Errorf("expected a stderr warning for the invalid pattern, got frames: %s", joined)
	}
	for _, m := range merged {
		if m == "/absolute/**" {
			t.Fatal("invalid pattern leaked into the merged exclude list")
		}
	}
}

// fakeSyftChattyMode env var: when set on the (re-executed) test binary, it
// acts as a chatty fake syft — >250 KiB of WARN lines on stderr before the
// SBOM on stdout. Using the compiled test binary as the "fake syft" keeps the
// stderr-drain regression test runnable on EVERY platform (the POSIX-script
// fakes elsewhere in this package cannot exec on Windows).
const fakeSyftChattyMode = "SBOM_TEST_FAKE_SYFT_MODE"

// TestMain intercepts the re-executed test binary's chatty fake-syft mode
// BEFORE the testing framework parses the syft-style CLI args ("scan", ...).
func TestMain(m *testing.M) {
	if os.Getenv(fakeSyftChattyMode) == "chatty-stderr" {
		// os.Args: [testBinary, "scan", <source>, "-o", "cyclonedx-json", ...]
		for i := 0; i < 3000; i++ {
			fmt.Fprintf(os.Stderr,
				"WARN unable to access path=/var/lib/kubelet/pods/%d/volume-subpaths/filler-data-line-padding\n", i)
		}
		fmt.Fprint(os.Stderr, "WARN FINAL-STDERR-TAIL-MARKER\n")
		fmt.Print(`{"bomFormat":"CycloneDX","components":[]}`)
		os.Exit(0)
	}
	os.Exit(m.Run())
}

// TestScanToTempFileDrainsLargeStderr is the regression test for the stderr
// pipe deadlock that froze SBOM collection on CHLOES-LAPTOP and kube-host-02:
// a fake syft emitting FAR more than the old 64 KiB LimitReader drain budget
// must complete (the continuous tailBuffer drain never lets the OS pipe fill),
// and the retained diagnostic must be the actual FINAL stderr lines, bounded
// by the tail capacity.
func TestScanToTempFileDrainsLargeStderr(t *testing.T) {
	exe, err := os.Executable()
	if err != nil {
		t.Fatalf("failed to resolve test executable: %v", err)
	}
	t.Setenv(fakeSyftChattyMode, "chatty-stderr")

	c := &Collector{Timeout: 30 * time.Second, SyftPath: exe}
	tmpPath, _, _, stderrText, err := c.scanToTempFile(
		context.Background(), exe, "dir:/", nil, 1024*1024, nil)
	if err != nil {
		t.Fatalf("scanToTempFile deadlocked or failed on chatty stderr: %v", err)
	}
	_ = os.Remove(tmpPath)

	// The retained diagnostic is bounded by the tail capacity ...
	if len(stderrText) > tailBufferSize {
		t.Errorf("stderr text exceeds tail capacity: %d > %d", len(stderrText), tailBufferSize)
	}
	// ... is actually the TAIL (the final marker line survives, not the first
	// 64 KiB of early WARN lines), and proves the drain continued past capacity.
	if !strings.Contains(stderrText, "FINAL-STDERR-TAIL-MARKER") {
		t.Errorf("final stderr line lost (drain regression); tail: %q", tailForError(stderrText, 200))
	}
	if len(stderrText) < tailBufferSize-1024 {
		t.Errorf("expected the tail to retain ~%d bytes of the >250 KiB stderr, got %d", tailBufferSize, len(stderrText))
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
		APIBaseURL:    server.URL,
		NodeID:        "host-guid-retry",
		Token:         "node-token",
		SyftPath:      syftPath,
		Timeout:       30 * time.Second,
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
		APIBaseURL:    server.URL,
		NodeID:        "host-guid-timeout",
		Token:         "node-token",
		SyftPath:      syftPath,
		Timeout:       500 * time.Millisecond,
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
		APIBaseURL:         server.URL,
		NodeID:             "host-guid-cap",
		Token:              "node-token",
		SyftPath:           syftPath,
		Timeout:            30 * time.Second,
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

func TestFormatDynamicExcludesHeader(t *testing.T) {
	if got := formatDynamicExcludesHeader(nil, 100); got != "" {
		t.Errorf("expected empty header for nil slice, got %q", got)
	}

	got := formatDynamicExcludesHeader([]string{"./mnt/a/**", "./data/pvc\n/**", "./ok/**", "bad,val"}, 25)
	if got != "./mnt/a/**,./ok/**" {
		t.Errorf("unexpected header value: %q", got)
	}

	// Never truncates mid-pattern when the next entry exceeds maxBytes.
	capped := formatDynamicExcludesHeader([]string{"./short/**", "./very-long-pattern/**"}, 12)
	if capped != "./short/**" {
		t.Errorf("expected clean entry boundary cap, got %q", capped)
	}
}

func TestScanToTempFile_DisablesFileMetadataAndEmitsProgress(t *testing.T) {
	if runtime.GOOS == "windows" {
		t.Skip("shell script test requires POSIX sh")
	}

	origInterval := scanProgressInterval
	scanProgressInterval = 30 * time.Millisecond
	t.Cleanup(func() { scanProgressInterval = origInterval })

	envCapture := filepath.Join(t.TempDir(), "metadata-env.txt")
	script := "#!/bin/sh\n" +
		"printf '%s' \"$SYFT_FILE_METADATA_SELECTION\" > '" + envCapture + "'\n" +
		"sleep 0.12\n" +
		"printf '%s' '{\"bomFormat\":\"CycloneDX\",\"specVersion\":\"1.6\",\"components\":[]}'\n"
	dir := t.TempDir()
	syftPath := filepath.Join(dir, "fake-syft-meta")
	if err := os.WriteFile(syftPath, []byte(script), 0o755); err != nil {
		t.Fatalf("failed to write fake syft: %v", err)
	}

	var mu sync.Mutex
	var lines []string
	c := &Collector{Timeout: 10 * time.Second, SyftPath: syftPath}
	tmpPath, _, _, _, err := c.scanToTempFile(context.Background(), syftPath, "dir:/", nil, 1024*1024, func(stream, line string) {
		mu.Lock()
		defer mu.Unlock()
		lines = append(lines, stream+": "+line)
	})
	if err != nil {
		t.Fatalf("scanToTempFile failed: %v", err)
	}
	_ = os.Remove(tmpPath)

	gotEnv, err := os.ReadFile(envCapture)
	if err != nil {
		t.Fatalf("failed to read captured env: %v", err)
	}
	if string(gotEnv) != "none" {
		t.Errorf("expected SYFT_FILE_METADATA_SELECTION=none, got %q", string(gotEnv))
	}

	mu.Lock()
	defer mu.Unlock()
	sawProgress := false
	for _, l := range lines {
		if strings.Contains(l, "Scan still running") {
			sawProgress = true
			break
		}
	}
	if !sawProgress {
		t.Errorf("expected periodic progress frame, got: %v", lines)
	}
}
