// Package sbom implements the scoped syft SBOM collector for controlplane-agent.
//
// Design constraints (see AGENTS.md + Trivy Security Scanning Enhancements plan):
//   - The daemon itself stays tiny: syft is an EXTERNAL binary invoked as a
//     short-lived subprocess (never linked in, never inside the heartbeat loop).
//   - The gzipped CycloneDX SBOM is streamed through gzip.NewWriter directly into
//     the outbound HTTPS upload; the full uncompressed SBOM is never buffered in RAM.
//   - Transient overhead only: the process exits after each collection and all
//     memory is freed immediately.
//   - Hosts never need a vulnerability database; the ControlPlane API runs the
//     pinned `trivy sbom` scanner centrally against the uploaded payload.
package sbom

import (
	"compress/gzip"
	"context"
	"crypto/tls"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"runtime"
	"strings"
	"time"
)

// DefaultTimeout bounds a single syft collection + upload run.
const DefaultTimeout = 180 * time.Second

// DefaultDownloadTimeout bounds the syft companion binary auto-install download
// (separate from the scan timeout so a slow download cannot eat into it).
const DefaultDownloadTimeout = 120 * time.Second

// Collector runs `syft` against scoped filesystem roots and uploads the
// gzipped CycloneDX SBOM to the ControlPlane API.
type Collector struct {
	// APIBaseURL is the HTTP(S) base of the ControlPlane API (derived from the
	// WebSocket hub URL when not configured explicitly).
	APIBaseURL string
	// NodeID is the agent's configured node identifier (the host GUID in
	// managed deployments); it addresses the upload endpoint.
	NodeID string
	// Token is the agent node token sent as a Bearer credential.
	Token string
	// Insecure allows self-signed TLS certificates (homelab default).
	Insecure bool
	// Timeout for the whole collection+upload run (default DefaultTimeout).
	Timeout time.Duration
	// SyftPath overrides the syft binary location (tests); when empty the
	// collector probes sidecar/PATH/fallback locations and auto-installs from
	// the ControlPlane API when syft is missing (unless DisableAutoInstall).
	SyftPath string
	// ExeDir overrides the directory probed for a sidecar syft binary
	// (defaults to the directory of the running agent executable).
	ExeDir string
	// DisableAutoInstall suppresses the on-demand syft download from the
	// ControlPlane API (set in negative unit tests).
	DisableAutoInstall bool
	// DownloadTimeout bounds the syft companion binary download
	// (default DefaultDownloadTimeout).
	DownloadTimeout time.Duration
	// HTTPClient overrides the upload/download client (tests); defaults to a
	// client honoring Insecure + Timeout.
	HTTPClient *http.Client
}

// Result summarizes one successful collection+upload pass.
type Result struct {
	SyftVersion       string
	CompressedBytes   int64
	UncompressedBytes int64
	PackageCount      int
}

// unixExcludes are glob patterns skipped on Linux/Unix roots. They bound CPU/IO
// on virtual filesystems, container storage, and package-manager caches.
//
// syft resolves --exclude patterns RELATIVE TO THE SCAN ROOT and only accepts
// patterns starting with './', '*/', or '**/' (see syft's
// directorysource.GetDirectoryExclusionFunctions: the './' prefix is stripped
// and the remainder is appended to the slash-normalized, symlink-resolved scan
// root — for `dir:/` that is '/'). Absolute patterns like '/proc/**' are
// rejected with "invalid exclusion pattern(s)" and abort the scan, so every
// entry below stays root-relative.
var unixExcludes = []string{
	"./proc/**",
	"./sys/**",
	"./dev/**",
	"./run/**",
	"./tmp/**",
	"./var/lib/containerd/**",
	"./var/lib/docker/**",
	"./var/lib/kubelet/pods/**",
	"./var/lib/containers/**",
	"./mnt/**",
	"./media/**",
	"**/.cache/**",
	"**/__pycache__/**",
	"**/node_modules/.cache/**",
}

// windowsExcludes are glob patterns skipped on Windows roots. syft slash-
// normalizes both the scan root (`dir:C:\` -> `C:/`) and every indexed path,
// and matches doublestar globs against those normalized paths — so patterns
// must use forward slashes and stay root-relative (backslash or drive-letter
// patterns are rejected by the resolver validation above).
var windowsExcludes = []string{
	"./Windows/WinSxS/**",
	"./Windows/Temp/**",
	`./$Recycle.Bin/**`,
	"**/.cache/**",
	"**/__pycache__/**",
}

// SelectExcludes returns the platform-appropriate syft --exclude patterns.
func SelectExcludes(goos string) []string {
	if goos == "windows" {
		return windowsExcludes
	}
	return unixExcludes
}

// SelectSource returns the syft scan source for the platform.
func SelectSource(goos string) string {
	if goos == "windows" {
		return `dir:C:\`
	}
	return "dir:/"
}

var versionPattern = regexp.MustCompile(`\d+\.\d+\.\d+`)

// ParseSyftVersion extracts a semantic version from `syft version` output
// (handles both 'syft 1.4.1' and 'version: 1.4.1' banner formats).
func ParseSyftVersion(output string) string {
	if m := versionPattern.FindString(output); m != "" {
		return m
	}
	return ""
}

// DeriveAPIBaseURL converts a WebSocket hub URL (ws://host:port/agent-hub or
// wss://host/agent-hub) into the API base URL (http://host:port / https://host).
// Returns an empty string when the hub URL cannot be parsed.
func DeriveAPIBaseURL(hubURL string) string {
	if strings.TrimSpace(hubURL) == "" {
		return ""
	}

	u, err := url.Parse(hubURL)
	if err != nil {
		return ""
	}

	switch u.Scheme {
	case "ws":
		u.Scheme = "http"
	case "wss":
		u.Scheme = "https"
	case "http", "https":
		// Already an HTTP(S) URL.
	default:
		return ""
	}

	u.Path = ""
	u.RawQuery = ""
	u.Fragment = ""
	u.RawPath = ""
	return strings.TrimRight(u.String(), "/")
}

func newDefaultClient(insecure bool, timeout time.Duration) *http.Client {
	transport := http.DefaultTransport.(*http.Transport).Clone()
	if insecure {
		transport.TLSClientConfig = &tls.Config{InsecureSkipVerify: true} // #nosec G402 -- homelab self-signed certificates
	}
	return &http.Client{Transport: transport, Timeout: timeout}
}

// exeDir returns the directory containing the running agent executable (the
// sidecar syft location used by install-agent.sh / install-agent.ps1), or ""
// when it cannot be determined.
func (c *Collector) exeDir() string {
	if strings.TrimSpace(c.ExeDir) != "" {
		return c.ExeDir
	}
	exe, err := os.Executable()
	if err != nil {
		return ""
	}
	return filepath.Dir(exe)
}

// downloadTimeout returns the effective syft download timeout.
func (c *Collector) downloadTimeout() time.Duration {
	if c.DownloadTimeout > 0 {
		return c.DownloadTimeout
	}
	return DefaultDownloadTimeout
}

// resolvedSyftPath returns the syft binary path. Resolution order:
//  1. an explicit SyftPath override (tests) — never auto-installs,
//  2. a sidecar binary next to the agent executable, PATH lookup, or
//     /usr/local/bin/syft (systemd units often run with a minimal PATH),
//  3. auto-install: download the pinned, SHA-256-verified companion binary
//     from the ControlPlane API (outbound HTTPS only; hosts need no internet
//     egress of their own), unless DisableAutoInstall is set.
func (c *Collector) resolvedSyftPath(ctx context.Context, onFrame func(streamType, line string)) (string, error) {
	if c.SyftPath != "" {
		return c.SyftPath, nil
	}

	exeDir := c.exeDir()
	for _, candidate := range CandidatePaths(exeDir, runtime.GOOS) {
		if isExecutableFile(candidate) {
			return candidate, nil
		}
	}

	if c.DisableAutoInstall {
		return "", fmt.Errorf("syft is not installed or not on PATH; install syft (https://github.com/anchore/syft) or disable SBOM scanning for this host")
	}

	arch, err := CanonicalArch(runtime.GOOS, runtime.GOARCH)
	if err != nil {
		return "", err
	}

	// A dedicated timeout context keeps a slow download from eating into the
	// syft scan budget.
	downloadCtx, cancel := context.WithTimeout(ctx, c.downloadTimeout())
	defer cancel()

	client := c.HTTPClient
	if client == nil {
		client = newDefaultClient(c.Insecure, c.downloadTimeout())
	}

	targetDir := exeDir
	if !isWritableDir(targetDir) {
		targetDir = fallbackInstallDir()
	}

	return InstallFromAPI(downloadCtx, client, c.APIBaseURL, arch, c.Token, targetDir, onFrame)
}

// timeout returns the effective run timeout.
func (c *Collector) timeout() time.Duration {
	if c.Timeout > 0 {
		return c.Timeout
	}
	return DefaultTimeout
}

// httpClient returns the upload client.
func (c *Collector) httpClient() *http.Client {
	if c.HTTPClient != nil {
		return c.HTTPClient
	}
	return newDefaultClient(c.Insecure, c.timeout())
}

// DetectVersion runs `syft version` and returns the parsed version string.
func (c *Collector) DetectVersion(ctx context.Context) (string, error) {
	syftPath, err := c.resolvedSyftPath(ctx, nil)
	if err != nil {
		return "", err
	}
	return c.detectVersionAtPath(ctx, syftPath)
}

// detectVersionAtPath runs `syft version` against an already-resolved binary.
func (c *Collector) detectVersionAtPath(ctx context.Context, syftPath string) (string, error) {
	runCtx, cancel := context.WithTimeout(ctx, 15*time.Second)
	defer cancel()

	cmd := exec.CommandContext(runCtx, syftPath, "version")
	out, err := cmd.Output()
	if err != nil {
		return "", fmt.Errorf("failed to run 'syft version': %w", err)
	}

	version := ParseSyftVersion(string(out))
	if version == "" {
		return "", fmt.Errorf("could not parse syft version from output: %s", strings.TrimSpace(string(out)))
	}
	return version, nil
}

// CollectAndUpload runs the scoped syft scan, streams the gzipped CycloneDX
// SBOM to POST {APIBaseURL}/api/v1/agents/{NodeID}/sbom, and reports progress
// lines through onFrame (stdout/stderr). The uncompressed SBOM is streamed
// through gzip.NewWriter and never buffered in RAM.
func (c *Collector) CollectAndUpload(ctx context.Context, onFrame func(streamType, line string)) (*Result, error) {
	if c.APIBaseURL == "" {
		return nil, fmt.Errorf("no API base URL configured for SBOM upload")
	}
	if c.NodeID == "" {
		return nil, fmt.Errorf("no node id configured for SBOM upload")
	}

	syftPath, err := c.resolvedSyftPath(ctx, onFrame)
	if err != nil {
		return nil, err
	}

	runCtx, cancel := context.WithTimeout(ctx, c.timeout())
	defer cancel()

	// Reuse the path resolved above (which may have just auto-installed syft
	// into a fallback directory that CandidatePaths would not re-probe).
	syftVersion, err := c.detectVersionAtPath(runCtx, syftPath)
	if err != nil {
		return nil, err
	}
	onFrame("stdout", fmt.Sprintf("[SBOM] Detected syft %s", syftVersion))

	source := SelectSource(runtime.GOOS)
	excludes := SelectExcludes(runtime.GOOS)

	args := []string{"scan", source, "-o", "cyclonedx-json"}
	for _, exclude := range excludes {
		args = append(args, "--exclude", exclude)
	}
	onFrame("stdout", fmt.Sprintf("[SBOM] Scanning %s (%d exclude patterns)...", source, len(excludes)))

	cmd := exec.CommandContext(runCtx, syftPath, args...)
	// Force-kill the process if it ignores context cancellation.
	cmd.WaitDelay = 10 * time.Second

	stdout, err := cmd.StdoutPipe()
	if err != nil {
		return nil, fmt.Errorf("failed to acquire syft stdout pipe: %w", err)
	}

	stderr, err := cmd.StderrPipe()
	if err != nil {
		return nil, fmt.Errorf("failed to acquire syft stderr pipe: %w", err)
	}

	if err := cmd.Start(); err != nil {
		return nil, fmt.Errorf("failed to start syft: %w", err)
	}

	// Drain stderr (bounded) so syft never blocks on a full pipe buffer.
	stderrDone := make(chan string, 1)
	go func() {
		data, _ := io.ReadAll(io.LimitReader(stderr, 64*1024))
		stderrDone <- strings.TrimSpace(string(data))
	}()

	// Pipeline: syft stdout -> raw counter -> gzip -> compressed counter -> HTTP body.
	pr, pw := io.Pipe()

	rawCounter := &byteCounter{}
	compressedCounter := &byteCounter{}
	gz := gzip.NewWriter(io.MultiWriter(pw, compressedCounter))

	streamDone := make(chan error, 1)
	go func() {
		_, copyErr := io.Copy(gz, io.TeeReader(stdout, rawCounter))
		if copyErr != nil {
			_ = pw.CloseWithError(copyErr)
			streamDone <- fmt.Errorf("syft output stream failed: %w", copyErr)
			return
		}
		if closeErr := gz.Close(); closeErr != nil {
			_ = pw.CloseWithError(closeErr)
			streamDone <- fmt.Errorf("gzip compression failed: %w", closeErr)
			return
		}
		_ = pw.Close()
		streamDone <- nil
	}()

	packageCount, uploadErr := c.uploadSBOM(runCtx, pr, syftVersion)

	// Drain the syft process regardless of the upload outcome. Both pipe readers
	// are joined BEFORE cmd.Wait() so Wait's pipe cleanup can never truncate a
	// concurrent read (deterministic stderr capture for diagnostics).
	streamErr := <-streamDone
	stderrText := <-stderrDone
	waitErr := cmd.Wait()

	if uploadErr != nil {
		// When syft itself failed, the downstream HTTP error (typically a 400
		// from CycloneDX validation of the truncated payload) would mask the
		// real cause: surface syft's exit status and stderr alongside it.
		if waitErr != nil {
			return nil, fmt.Errorf("SBOM upload failed: %w (syft exit: %v; stderr: %s)",
				uploadErr, waitErr, truncateForError(stderrText, 512))
		}
		return nil, fmt.Errorf("SBOM upload failed: %w", uploadErr)
	}
	if streamErr != nil {
		return nil, streamErr
	}
	if waitErr != nil {
		// syft exited non-zero even though the (partial/empty) payload uploaded:
		// report the scan failure with its stderr instead of a false success.
		msg := fmt.Sprintf("syft scan failed: %v", waitErr)
		if stderrText != "" {
			msg += ": " + truncateForError(stderrText, 512)
		}
		return nil, errors.New(msg)
	}

	result := &Result{
		SyftVersion:       syftVersion,
		CompressedBytes:   compressedCounter.count,
		UncompressedBytes: rawCounter.count,
		PackageCount:      packageCount,
	}

	onFrame("stdout", fmt.Sprintf("[SBOM] Uploaded %d compressed bytes (%d uncompressed, %d components)",
		result.CompressedBytes, result.UncompressedBytes, result.PackageCount))

	if stderrText != "" {
		onFrame("stderr", truncateForError(stderrText, 512))
	}

	return result, nil
}

// truncateForError bounds a diagnostic string for error messages/frames.
func truncateForError(s string, max int) string {
	if len(s) <= max {
		return s
	}
	return s[:max]
}

func (c *Collector) uploadSBOM(ctx context.Context, body io.Reader, syftVersion string) (int, error) {
	endpoint := fmt.Sprintf("%s/api/v1/agents/%s/sbom",
		strings.TrimRight(c.APIBaseURL, "/"),
		url.PathEscape(c.NodeID))

	req, err := http.NewRequestWithContext(ctx, http.MethodPost, endpoint, body)
	if err != nil {
		return 0, err
	}

	req.Header.Set("Authorization", "Bearer "+c.Token)
	req.Header.Set("Content-Type", "application/gzip")
	req.Header.Set("X-Syft-Version", syftVersion)

	client := c.httpClient()
	resp, err := client.Do(req)
	if err != nil {
		return 0, err
	}
	defer resp.Body.Close()

	respBody, _ := io.ReadAll(io.LimitReader(resp.Body, 64*1024))

	if resp.StatusCode != http.StatusOK {
		return 0, fmt.Errorf("API returned HTTP %d: %s", resp.StatusCode, strings.TrimSpace(string(respBody)))
	}

	var receipt struct {
		PackageCount int `json:"packageCount"`
	}
	_ = json.Unmarshal(respBody, &receipt)
	return receipt.PackageCount, nil
}

// byteCounter counts bytes flowing through one stage of the streaming pipeline.
type byteCounter struct {
	count int64
}

func (w *byteCounter) Write(p []byte) (int, error) {
	w.count += int64(len(p))
	return len(p), nil
}
