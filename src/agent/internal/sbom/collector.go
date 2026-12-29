// Package sbom implements the scoped syft SBOM collector for controlplane-agent.
//
// Design constraints (see AGENTS.md + Trivy Security Scanning Enhancements plan):
//   - The daemon itself stays tiny: syft is an EXTERNAL binary invoked as a
//     short-lived subprocess (never linked in, never inside the heartbeat loop).
//   - TWO-PHASE collection: phase 1 streams syft's uncompressed output through
//     gzip.NewWriter directly into a bounded temporary file (the full
//     uncompressed SBOM is never buffered in RAM, and NO HTTP request is open
//     while syft scans); phase 2 uploads the completed temp file with a known
//     Content-Length and req.GetBody so transient HTTP/2 stream resets can be
//     retried. Streaming the upload DURING the scan held an idle HTTP/2 POST
//     open across ingress-nginx for the entire scan; any peer reset/GOAWAY/
//     PROTOCOL_ERROR was unretriable (no GetBody) and masked the real scan
//     outcome behind the transport error.
//   - Transient overhead only: the process exits after each collection and all
//     memory is freed immediately; the temp file is removed after upload (or on
//     any failure/cancellation path).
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
	"strconv"
	"strings"
	"time"
)

// DefaultTimeout bounds the phase-1 syft SCAN (the field keeps its historical
// name for backward compatibility). 15 minutes aligns with the API's default
// SecurityAuditSettings.SbomScanTimeoutMinutes; the earlier 420s (7 minute)
// wall killed syft mid-scan on hosts like WIN-TITA-SERVER long before the API
// dispatcher's own budget elapsed. The API dispatcher overrides this per
// collection via the '--timeout-seconds' command arg (see ParseScanTimeoutArgs);
// older dispatchers keep this compiled-in default.
const DefaultTimeout = 15 * time.Minute

// MinScanTimeout and MaxScanTimeout clamp the dispatcher-provided
// '--timeout-seconds' value so a malformed setting can never yield a
// near-zero (or unbounded) scan budget.
const (
	MinScanTimeout = 60 * time.Second
	MaxScanTimeout = 120 * time.Minute
)

// DefaultUploadTimeout bounds a SINGLE upload attempt (phase 2). Each attempt is
// individually bounded so a stalled connection cannot consume the whole budget;
// transient failures are retried up to DefaultMaxUploadAttempts times.
const DefaultUploadTimeout = 60 * time.Second

// DefaultDownloadTimeout bounds the syft companion binary auto-install download
// (separate from the scan timeout so a slow download cannot eat into it).
const DefaultDownloadTimeout = 120 * time.Second

// DefaultMaxCompressedBytes caps the phase-1 gzipped output. Mirrors the API's
// SecurityAuditOptions.MaxSbomUploadBytes so an oversized payload is rejected
// locally (before any upload) instead of bouncing off the server's 413.
const DefaultMaxCompressedBytes int64 = 25 * 1024 * 1024

// DefaultMaxUploadAttempts is the total number of upload attempts (initial +
// retries) on transient transport errors and retryable HTTP statuses.
const DefaultMaxUploadAttempts = 3

// retryBackoffs are the inter-attempt upload delays (indexed by attempt-1,
// clamped to the last entry). Package-level so unit tests can shrink them.
var retryBackoffs = []time.Duration{1 * time.Second, 3 * time.Second}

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
	// Timeout for the phase-1 syft scan (default DefaultTimeout).
	Timeout time.Duration
	// UploadTimeout bounds a single phase-2 upload attempt (default
	// DefaultUploadTimeout).
	UploadTimeout time.Duration
	// MaxCompressedBytes caps the phase-1 gzipped payload (default
	// DefaultMaxCompressedBytes, matching the API upload cap).
	MaxCompressedBytes int64
	// MaxUploadAttempts bounds total phase-2 upload attempts, including the
	// initial one (default DefaultMaxUploadAttempts).
	MaxUploadAttempts int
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
	// Proxmox hypervisors: lxcfs is a FUSE mirror of /proc and /sys that made
	// syft crawl virtual filesystems deep into the scan (live proxmox stderr
	// showed [0148] still traversing /var/lib/lxcfs), and var/lib/vz holds VM
	// disk images, templates, ISOs and vzdump backups (multi-GB binaries).
	"./var/lib/lxcfs/**",
	"./var/lib/vz/**",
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
//
// The OS tree is excluded wholesale: Windows OS vulnerabilities are reported
// natively via Windows Update (MsrcSeverity / CveIDs), and WinSxS/System32/
// SysWOW64 alone hold tens of thousands of binaries — live diagnostics on
// WIN-TITA-SERVER showed a full `dir:C:\` scan stalling syft's filetree
// indexing far past any sane budget.
var windowsExcludes = []string{
	"./Windows/**",
	// System/virtual/reparse-point roots and NTFS junction loops.
	`./$Recycle.Bin/**`,
	"./$WinREAgent/**",
	"./System Volume Information/**",
	"./Recovery/**",
	"./Config.Msi/**",
	"./PerfLogs/**",
	"./Documents and Settings/**",
	"./Users/All Users/**",
	"./Users/Default User/**",
	"./Program Files/WindowsApps/**",
	// Heavy per-user caches / temp directories (keeps runtimes & apps).
	"**/AppData/Local/Temp/**",
	"**/AppData/Local/Microsoft/**",
	"**/AppData/Local/Packages/**",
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

// SelectSource returns the syft scan source for the platform. On Windows it
// resolves %SystemDrive% so hosts installed on a drive other than C: are
// scanned correctly (falling back to C:\ when the variable is unset).
func SelectSource(goos string) string {
	if goos == "windows" {
		return windowsScanSource()
	}
	return "dir:/"
}

// windowsScanSource resolves the system drive for the Windows scan source
// (e.g. SystemDrive='D:' -> `dir:D:\`), falling back to `dir:C:\`.
func windowsScanSource() string {
	drive := strings.TrimRight(strings.TrimSpace(os.Getenv("SystemDrive")), `\/`)
	if drive == "" {
		return `dir:C:\`
	}
	return fmt.Sprintf("dir:%s\\", drive)
}

// ParseScanTimeoutArgs extracts the phase-1 scan timeout from the
// 'collect_sbom' command args sent by the API dispatcher (either
// ["--timeout-seconds", "900"] or ["--timeout-seconds=900"]). Unknown or
// malformed args fall back to DefaultTimeout; parsed values are clamped into
// [MinScanTimeout, MaxScanTimeout].
func ParseScanTimeoutArgs(args []string) time.Duration {
	for i, arg := range args {
		var value string
		switch {
		case arg == "--timeout-seconds":
			if i+1 >= len(args) {
				return DefaultTimeout
			}
			value = args[i+1]
		case strings.HasPrefix(arg, "--timeout-seconds="):
			value = strings.TrimPrefix(arg, "--timeout-seconds=")
		default:
			continue
		}

		seconds, err := strconv.Atoi(strings.TrimSpace(value))
		if err != nil {
			return DefaultTimeout
		}
		return clampScanTimeout(time.Duration(seconds) * time.Second)
	}
	return DefaultTimeout
}

// clampScanTimeout bounds a parsed scan timeout into
// [MinScanTimeout, MaxScanTimeout].
func clampScanTimeout(d time.Duration) time.Duration {
	if d < MinScanTimeout {
		return MinScanTimeout
	}
	if d > MaxScanTimeout {
		return MaxScanTimeout
	}
	return d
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

// timeout returns the effective phase-1 scan timeout.
func (c *Collector) timeout() time.Duration {
	if c.Timeout > 0 {
		return c.Timeout
	}
	return DefaultTimeout
}

// uploadTimeout returns the effective per-attempt upload timeout.
func (c *Collector) uploadTimeout() time.Duration {
	if c.UploadTimeout > 0 {
		return c.UploadTimeout
	}
	return DefaultUploadTimeout
}

// maxCompressedBytes returns the effective phase-1 compressed output cap.
func (c *Collector) maxCompressedBytes() int64 {
	if c.MaxCompressedBytes > 0 {
		return c.MaxCompressedBytes
	}
	return DefaultMaxCompressedBytes
}

// maxUploadAttempts returns the effective total upload attempt budget.
func (c *Collector) maxUploadAttempts() int {
	if c.MaxUploadAttempts > 0 {
		return c.MaxUploadAttempts
	}
	return DefaultMaxUploadAttempts
}

// httpClient returns the upload client. Its overall timeout bounds a SINGLE
// attempt only; retry pacing is handled per attempt via request contexts.
func (c *Collector) httpClient() *http.Client {
	if c.HTTPClient != nil {
		return c.HTTPClient
	}
	return newDefaultClient(c.Insecure, c.uploadTimeout())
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
	// Suppress syft's outbound "checking if a new version of syft is available"
	// probe: homelab hosts have no internet egress, and the check only adds
	// latency to every invocation.
	cmd.Env = append(os.Environ(), "SYFT_CHECK_FOR_APP_UPDATE=false")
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

// CollectAndUpload runs the scoped syft scan into a gzipped temp file (phase 1,
// no HTTP request open during the scan), then uploads the completed file to
// POST {APIBaseURL}/api/v1/agents/{NodeID}/sbom with a known Content-Length and
// req.GetBody (phase 2, bounded retries on transient errors), reporting progress
// lines through onFrame (stdout/stderr). The uncompressed SBOM is streamed
// through gzip.NewWriter into the temp file and never buffered in RAM.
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

	// Reuse the path resolved above (which may have just auto-installed syft
	// into a fallback directory that CandidatePaths would not re-probe).
	syftVersion, err := c.detectVersionAtPath(ctx, syftPath)
	if err != nil {
		return nil, err
	}
	onFrame("stdout", fmt.Sprintf("[SBOM] Detected syft %s", syftVersion))

	source := SelectSource(runtime.GOOS)
	excludes := SelectExcludes(runtime.GOOS)

	onFrame("stdout", fmt.Sprintf("[SBOM] Scanning %s (%d exclude patterns)...", source, len(excludes)))

	tmpPath, rawBytes, compressedBytes, stderrText, err := c.scanToTempFile(
		ctx, syftPath, source, excludes, c.maxCompressedBytes())
	if err != nil {
		// Scan failed, timed out, exceeded the compressed cap, or was cancelled:
		// report the REAL scan outcome and open no HTTP request at all.
		return nil, err
	}
	// The temp file must survive every upload attempt/retry (req.GetBody rewinds
	// it), so removal happens only after uploadSBOMFile returns.
	defer func() { _ = os.Remove(tmpPath) }()

	onFrame("stdout", fmt.Sprintf("[SBOM] Scan complete (%d compressed bytes, %d uncompressed); uploading...",
		compressedBytes, rawBytes))

	packageCount, err := c.uploadSBOMFile(ctx, tmpPath, compressedBytes, syftVersion, onFrame)
	if err != nil {
		return nil, err
	}

	result := &Result{
		SyftVersion:       syftVersion,
		CompressedBytes:   compressedBytes,
		UncompressedBytes: rawBytes,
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

// tailForError returns the END of a diagnostic string (bounded to max bytes),
// preserving the most recent syft progress/warning lines. On a timeout the
// first line of a long stderr is typically an early WARN that says nothing
// about what syft was doing when the deadline hit — the tail does.
func tailForError(s string, max int) string {
	if len(s) <= max {
		return s
	}
	return s[len(s)-max:]
}

// errCompressedSizeLimitExceeded is returned by limitedWriter once the gzipped
// SBOM output passes the phase-1 cap.
var errCompressedSizeLimitExceeded = errors.New("compressed SBOM payload exceeds size cap")

// limitedWriter fails writes that would push the total past limit bytes.
type limitedWriter struct {
	w     io.Writer
	left  int64
	err   error
}

func (lw *limitedWriter) Write(p []byte) (int, error) {
	if lw.err != nil {
		return 0, lw.err
	}
	if int64(len(p)) > lw.left {
		lw.err = errCompressedSizeLimitExceeded
		return 0, lw.err
	}
	n, err := lw.w.Write(p)
	lw.left -= int64(n)
	return n, err
}

// scanToTempFile runs the scoped syft scan and streams its gzipped CycloneDX
// output into a bounded temporary file. NO HTTP request is opened while syft
// scans. Returns the temp file path (caller removes it on success), byte counts
// (raw/compressed), bounded stderr text, and an error whose precedence is:
// operator cancellation > compressed cap > scan timeout > stream failure >
// non-zero exit > close failure.
func (c *Collector) scanToTempFile(
	ctx context.Context,
	syftPath, source string,
	excludes []string,
	maxCompressed int64,
) (tmpPath string, rawBytes, compressedBytes int64, stderrText string, err error) {
	scanCtx, cancel := context.WithTimeout(ctx, c.timeout())
	defer cancel()

	tmpFile, err := os.CreateTemp("", "controlplane-sbom-*.cdx.json.gz")
	if err != nil {
		return "", 0, 0, "", fmt.Errorf("failed to create SBOM temp file: %w", err)
	}
	tmpPath = tmpFile.Name()
	// Capture the path in a local: the named return value tmpPath is overwritten
	// by every `return ""` on the error paths, which would defeat this cleanup.
	tempFilePath := tmpFile.Name()
	removeTmp := true
	defer func() {
		if removeTmp {
			_ = os.Remove(tempFilePath)
		}
	}()

	args := []string{"scan", source, "-o", "cyclonedx-json"}
	for _, exclude := range excludes {
		args = append(args, "--exclude", exclude)
	}

	cmd := exec.CommandContext(scanCtx, syftPath, args...)
	// Force-kill the process if it ignores context cancellation.
	cmd.WaitDelay = 10 * time.Second
	// Suppress syft's outbound update check (see detectVersionAtPath).
	cmd.Env = append(os.Environ(), "SYFT_CHECK_FOR_APP_UPDATE=false")

	stdout, err := cmd.StdoutPipe()
	if err != nil {
		return "", 0, 0, "", fmt.Errorf("failed to acquire syft stdout pipe: %w", err)
	}

	stderr, err := cmd.StderrPipe()
	if err != nil {
		return "", 0, 0, "", fmt.Errorf("failed to acquire syft stderr pipe: %w", err)
	}

	scanStarted := time.Now()
	if err := cmd.Start(); err != nil {
		return "", 0, 0, "", fmt.Errorf("failed to start syft: %w", err)
	}

	// Drain stderr (bounded) so syft never blocks on a full pipe buffer.
	stderrDone := make(chan string, 1)
	go func() {
		data, _ := io.ReadAll(io.LimitReader(stderr, 64*1024))
		stderrDone <- strings.TrimSpace(string(data))
	}()

	// Pipeline: syft stdout -> raw counter -> gzip -> compressed counter ->
	// capped temp file. The uncompressed SBOM never accumulates in RAM.
	rawCounter := &byteCounter{}
	compressedCounter := &byteCounter{}
	limited := &limitedWriter{w: io.MultiWriter(tmpFile, compressedCounter), left: maxCompressed}
	gz := gzip.NewWriter(limited)

	streamDone := make(chan error, 1)
	go func() {
		_, copyErr := io.Copy(gz, io.TeeReader(stdout, rawCounter))
		if copyErr != nil {
			// Kill syft immediately when the cap tripped (or on a broken stream)
			// instead of letting it scan to completion into a failed writer.
			cancel()
			streamDone <- copyErr
			return
		}
		if closeErr := gz.Close(); closeErr != nil {
			streamDone <- fmt.Errorf("gzip compression failed: %w", closeErr)
			return
		}
		streamDone <- nil
	}()

	// Join both pipe readers BEFORE cmd.Wait() so Wait's pipe cleanup can never
	// truncate a concurrent read (deterministic stderr capture for diagnostics).
	streamErr := <-streamDone
	stderrText = <-stderrDone
	waitErr := cmd.Wait()
	closeErr := tmpFile.Close()

	rawBytes = rawCounter.count
	compressedBytes = compressedCounter.count

	// Error precedence — the real scan outcome must never be masked.
	if ctx.Err() != nil {
		// Operator cancellation (or agent shutdown): propagate the sentinel so
		// the caller emits the cancel frame cleanly. No upload is attempted.
		return "", 0, 0, stderrText, context.Canceled
	}
	if errors.Is(streamErr, errCompressedSizeLimitExceeded) {
		return "", 0, 0, stderrText, fmt.Errorf("SBOM compressed payload exceeds %d byte cap", maxCompressed)
	}
	if errors.Is(scanCtx.Err(), context.DeadlineExceeded) {
		// Report the configured budget, the elapsed wall time, and the TAIL of
		// stderr (the last lines syft emitted before the deadline — far more
		// diagnostic than the leading WARN line).
		elapsed := time.Since(scanStarted).Round(time.Second)
		msg := fmt.Sprintf("syft scan timed out after %s (elapsed %s)", c.timeout(), elapsed)
		if stderrText != "" {
			msg += ": " + tailForError(stderrText, 512)
		}
		return "", 0, 0, stderrText, errors.New(msg)
	}
	if streamErr != nil {
		return "", 0, 0, stderrText, fmt.Errorf("syft output stream failed: %w", streamErr)
	}
	if waitErr != nil {
		// syft exited non-zero (or was killed): report the scan failure with its
		// exit status and stderr instead of a false success or a partial upload.
		msg := fmt.Sprintf("syft scan failed: %v", waitErr)
		if stderrText != "" {
			msg += ": " + truncateForError(stderrText, 512)
		}
		return "", 0, 0, stderrText, errors.New(msg)
	}
	if closeErr != nil {
		return "", 0, 0, stderrText, fmt.Errorf("failed to finalize SBOM temp file: %w", closeErr)
	}

	// Success: hand the temp file to the caller (which owns its removal).
	removeTmp = false
	return tmpPath, rawBytes, compressedBytes, stderrText, nil
}

// uploadSBOMFile POSTs the completed gzipped SBOM temp file with a known
// Content-Length and req.GetBody, retrying transient transport errors and
// retryable HTTP statuses (408/429/502/503/504) up to the attempt budget.
// Non-retryable client errors (400/401/403/404/413, ...) return immediately.
func (c *Collector) uploadSBOMFile(
	ctx context.Context,
	tmpPath string,
	compressedBytes int64,
	syftVersion string,
	onFrame func(streamType, line string),
) (int, error) {
	endpoint := fmt.Sprintf("%s/api/v1/agents/%s/sbom",
		strings.TrimRight(c.APIBaseURL, "/"),
		url.PathEscape(c.NodeID))

	client := c.httpClient()
	maxAttempts := c.maxUploadAttempts()

	for attempt := 1; attempt <= maxAttempts; attempt++ {
		if err := ctx.Err(); err != nil {
			return 0, err
		}

		attemptCtx, cancelAttempt := context.WithTimeout(ctx, c.uploadTimeout())

		f, err := os.Open(tmpPath)
		if err != nil {
			cancelAttempt()
			return 0, fmt.Errorf("failed to open SBOM temp file: %w", err)
		}

		req, err := http.NewRequestWithContext(attemptCtx, http.MethodPost, endpoint, f)
		if err != nil {
			_ = f.Close()
			cancelAttempt()
			return 0, err
		}
		req.ContentLength = compressedBytes
		// GetBody lets the HTTP transport rewind the payload on a retried stream
		// (the http2.Transport PROTOCOL_ERROR case that killed the old streaming
		// collector) even when this attempt's body reader is already consumed.
		req.GetBody = func() (io.ReadCloser, error) { return os.Open(tmpPath) }
		req.Header.Set("Authorization", "Bearer "+c.Token)
		req.Header.Set("Content-Type", "application/gzip")
		req.Header.Set("X-Syft-Version", syftVersion)

		resp, err := client.Do(req)
		if err != nil {
			_ = f.Close()
			cancelAttempt()
			if ctx.Err() != nil {
				// Outer cancellation (operator cancel / shutdown): propagate the
				// sentinel instead of burning retries.
				return 0, ctx.Err()
			}
			if attempt < maxAttempts {
				c.waitBeforeRetry(ctx, attempt, maxAttempts, err.Error(), onFrame)
				continue
			}
			return 0, fmt.Errorf("SBOM upload failed after %d attempts: %w", maxAttempts, err)
		}

		respBody, _ := io.ReadAll(io.LimitReader(resp.Body, 64*1024))
		status := resp.StatusCode
		_ = resp.Body.Close()
		_ = f.Close()
		cancelAttempt()

		if status == http.StatusOK {
			var receipt struct {
				PackageCount int `json:"packageCount"`
			}
			_ = json.Unmarshal(respBody, &receipt)
			return receipt.PackageCount, nil
		}

		lastErr := fmt.Errorf("API returned HTTP %d: %s", status, strings.TrimSpace(string(respBody)))
		if !isRetryableStatus(status) {
			return 0, lastErr
		}
		if attempt < maxAttempts {
			c.waitBeforeRetry(ctx, attempt, maxAttempts, lastErr.Error(), onFrame)
			continue
		}
		return 0, fmt.Errorf("SBOM upload failed after %d attempts: %w", maxAttempts, lastErr)
	}

	return 0, fmt.Errorf("SBOM upload failed after %d attempts", maxAttempts)
}

// isRetryableStatus reports whether an upload HTTP status is a transient
// failure worth retrying (gateway/timeout/rate-limit). Client errors such as
// 400/401/403/404/413 are deterministic and never retried.
func isRetryableStatus(status int) bool {
	switch status {
	case http.StatusRequestTimeout,
		http.StatusTooManyRequests,
		http.StatusBadGateway,
		http.StatusServiceUnavailable,
		http.StatusGatewayTimeout:
		return true
	default:
		return false
	}
}

// waitBeforeRetry emits a progress frame and sleeps for the attempt's backoff,
// aborting early on outer cancellation.
func (c *Collector) waitBeforeRetry(
	ctx context.Context,
	attempt, maxAttempts int,
	reason string,
	onFrame func(streamType, line string),
) {
	backoff := retryBackoffs[min(attempt-1, len(retryBackoffs)-1)]
	onFrame("stdout", fmt.Sprintf("[SBOM] Upload attempt %d/%d failed (%s); retrying in %s...",
		attempt, maxAttempts, reason, backoff))

	timer := time.NewTimer(backoff)
	defer timer.Stop()
	select {
	case <-ctx.Done():
	case <-timer.C:
	}
}

// byteCounter counts bytes flowing through one stage of the streaming pipeline.
type byteCounter struct {
	count int64
}

func (w *byteCounter) Write(p []byte) (int, error) {
	w.count += int64(len(p))
	return len(p), nil
}
