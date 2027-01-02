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
	"sync/atomic"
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

// MinScanTimeout is retained for backward compatibility with older callers;
// the dispatcher-provided '--timeout-seconds' value is NO LONGER clamped
// (chunked scans accept any positive budget, and 0 means "no deadline":
// only parent cancellation bounds the scan). Negative values fall back to
// DefaultTimeout.
const MinScanTimeout = 60 * time.Second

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
	// ExtraExcludes are operator-configured syft --exclude patterns supplied by
	// the API dispatcher via repeatable '--exclude <pattern>' command args
	// (global SecurityAuditSettings.SbomExtraExcludes + per-host
	// AgentState.SbomExcludePatternsJson). They are merged (validated, then
	// deduplicated) with the static per-OS excludes and the Linux dynamic
	// /proc/mounts excludes; invalid patterns are warned about and skipped
	// without aborting the scan.
	ExtraExcludes []string
	// NoDeadline disables the scan deadline entirely: the syft subprocess is
	// bounded ONLY by the parent context (operator cancellation / agent
	// shutdown). Set when the dispatcher passes '--timeout-seconds 0'.
	NoDeadline bool
	// ChunkRun carries the chunked execution options (nil on the legacy
	// monolithic path).
	ChunkRun *ChunkRunOptions
}

// DefaultMaxDynamicExcludesHeaderBytes bounds the optional
// X-Syft-Dynamic-Excludes header sent on upload so reverse proxies never reject
// the request for oversized headers.
const maxDynamicExcludesHeaderBytes = 3072

// scanProgressInterval controls how often scanToTempFile emits a liveness line
// while syft is indexing (so live job logs distinguish active work from hangs).
var scanProgressInterval = 60 * time.Second

// Result summarizes one successful collection+upload pass.
type Result struct {
	SyftVersion       string
	CompressedBytes   int64
	UncompressedBytes int64
	PackageCount      int
	DynamicExcludes   []string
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
	// Whole kubelet tree: pods, plugins (CSI driver trees with live Longhorn
	// PVC globalmount data), plugins_registry, and volume-subpaths. The narrower
	// './var/lib/kubelet/pods/**' missed CSI plugin mounts, so syft crawled
	// live pod volumes on kube-host-02 until the scan timeout fired.
	"./var/lib/kubelet/**",
	"./var/lib/containers/**",
	// Custom kubelet/containerd/docker/Longhorn data roots (kube-host-02 keeps
	// its container + Longhorn storage under /data).
	"./data/kubelet/**",
	"./data/containerd/**",
	"./data/docker/**",
	"./data/longhorn/**",
	"./data/replicas/**",
	"./var/lib/longhorn/**",
	// Non-standard kubelet roots: any nested kubelet pods/plugins tree.
	"**/kubelet/pods/**",
	"**/kubelet/plugins/**",
	// Proxmox hypervisors: lxcfs is a FUSE mirror of /proc and /sys that made
	// syft crawl virtual filesystems deep into the scan (live proxmox stderr
	// showed [0148] still traversing /var/lib/lxcfs), and var/lib/vz holds VM
	// disk images, templates, ISOs and vzdump backups (multi-GB binaries).
	"./var/lib/lxcfs/**",
	"./var/lib/vz/**",
	// LXC container rootfses: each container is a complete (often DIFFERENT)
	// OS with its own dpkg/rpm database. On proxmox (Debian 13) syft swept a
	// nested Debian 12 CT rootfs and the API reported its packages (sudo
	// 1.9.13p3-1+deb12u2, curl 7.88.1-10+deb12u12, ...) as host vulnerabilities
	// next to the real Tier-1 OS inventory. ZFS-backed CT/VM subvolumes are
	// covered dynamically by the zfs excludes in mounts.go, which skip ZFS
	// datasets mounted OUTSIDE canonical OS paths (Proxmox pool legacy mounts
	// like /rpool); datasets mounted at FHS paths are the host OS on
	// split-dataset ZFS-on-root hosts and stay scanned.
	"./var/lib/lxc/**",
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
	// AgentMesh holds restricted-ACL session state (.state/auth-vault), runner
	// internals, tools, and large repo clones: syft hit "Access is denied" on
	// CHLOES-LAPTOP and crawled tens of GB of non-software data on CHRIS-DESKTOP.
	"./AgentMesh/**",
	// High-churn Windows workstation/server directories (CI runners, OneDrive,
	// Windows upgrade staging, SQL Server media/caches).
	"./GitLab-Runner/**",
	"./OneDriveTemp/**",
	"**/OneDrive/**",
	"./$Windows.~WS/**",
	"./SQL2022/**",
	// Bulk non-software workstation directories (game installs, OEM driver
	// packs, container storage on Windows hosts).
	"./XboxGames/**",
	"./SWSetup/**",
	"./ProgramData/Docker/**",
	"./ProgramData/containerd/**",
	// Heavy per-user caches / temp directories (keeps runtimes & apps).
	"**/AppData/Local/Temp/**",
	"**/AppData/Local/Microsoft/**",
	"**/AppData/Local/Packages/**",
	"**/.cache/**",
	"**/__pycache__/**",
	// Heavy package caches, virtual disk images, game libraries, and personal
	// media/doc trees that stall syft indexing on Windows workstations/servers.
	// Trade-off: npm/Electron packages under node_modules and per-user app data
	// under AppData/Roaming will not appear in Windows host SBOMs; global
	// runtimes under Program Files, Program Files (x86), ProgramData, and
	// AppData/Local/Programs remain scanned. All patterns are forward-slash,
	// root-relative globs (syft slash-normalizes every indexed path).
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
// ["--timeout-seconds", "900"] or ["--timeout-seconds=900"]).
//
// Semantics (chunked SBOM v1):
//   - 0        -> 0, meaning NO deadline: only parent cancellation bounds the
//     scan (per-chunk budgets on the chunked path; whole-run on the legacy
//     monolithic path).
//   - positive -> accepted verbatim with NO upper cap (the old 120-minute
//     MaxScanTimeout clamp is gone; long chunked runs are legitimate).
//   - negative, malformed, or missing -> DefaultTimeout.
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
		if seconds < 0 {
			return DefaultTimeout
		}
		return time.Duration(seconds) * time.Second
	}
	return DefaultTimeout
}

// ChunkRunOptions carries the chunked SBOM execution parameters parsed from
// the 'collect_sbom' command args (see ParseChunkRunArgs).
type ChunkRunOptions struct {
	// RunID is the API-dispatched run identifier (uuid) echoed back in every
	// chunk metadata report ('--run-id').
	RunID string
	// ChunkConcurrency is the bounded worker pool size (default/min 1).
	ChunkConcurrency int
	// ChunkIDs restricts the plan to these chunk ids (repeatable
	// '--chunk-id').
	ChunkIDs []string
	// Roots restricts the plan to these chunk roots (repeatable '--root').
	Roots []string
	// SplitUserDirs expands C:\Users into per-user sub-chunks.
	SplitUserDirs bool
	// IncludeTier1 also runs the Tier 1 fast OS inventory upload alongside
	// the chunked SBOM run (best-effort; failures are frames, never fatal).
	IncludeTier1 bool
}

// chunkArgFlags are the command args that switch 'collect_sbom' onto the
// chunked execution path. When NONE of them is present (older servers
// dispatching a plain collect_sbom), the monolithic scan path runs unchanged.
var chunkArgFlags = []string{
	"--run-id",
	"--chunk-concurrency",
	"--chunk-id",
	"--root",
	"--split-user-dirs",
	"--include-tier1",
}

// HasChunkedSBOMArgs reports whether the dispatcher args request the chunked
// SBOM execution path (any chunking arg present). Older dispatchers send none
// of these and keep the monolithic path.
func HasChunkedSBOMArgs(args []string) bool {
	for _, arg := range args {
		for _, flag := range chunkArgFlags {
			if arg == flag || strings.HasPrefix(arg, flag+"=") {
				return true
			}
		}
	}
	return false
}

// ParseChunkRunArgs extracts the chunked SBOM execution options from the
// 'collect_sbom' command args: '--run-id <uuid>' (or '='), repeatable
// '--chunk-id <id>' / '--root <path>' (spaced or '=' forms),
// '--chunk-concurrency <N>' (default 1, min 1), and the '--split-user-dirs'
// / '--include-tier1' boolean flags (presence, or '=true'/'=false').
func ParseChunkRunArgs(args []string) ChunkRunOptions {
	opts := ChunkRunOptions{ChunkConcurrency: 1}

	for i, arg := range args {
		var value string
		isBool := false
		switch {
		case arg == "--run-id":
			if i+1 >= len(args) {
				continue
			}
			value = args[i+1]
		case strings.HasPrefix(arg, "--run-id="):
			value = strings.TrimPrefix(arg, "--run-id=")
		case arg == "--chunk-concurrency":
			if i+1 >= len(args) {
				continue
			}
			value = args[i+1]
		case strings.HasPrefix(arg, "--chunk-concurrency="):
			value = strings.TrimPrefix(arg, "--chunk-concurrency=")
		case arg == "--chunk-id":
			if i+1 >= len(args) {
				continue
			}
			value = args[i+1]
		case strings.HasPrefix(arg, "--chunk-id="):
			value = strings.TrimPrefix(arg, "--chunk-id=")
		case arg == "--root":
			if i+1 >= len(args) {
				continue
			}
			value = args[i+1]
		case strings.HasPrefix(arg, "--root="):
			value = strings.TrimPrefix(arg, "--root=")
		case arg == "--split-user-dirs":
			isBool = true
			value = "true"
		case strings.HasPrefix(arg, "--split-user-dirs="):
			isBool = true
			value = strings.TrimPrefix(arg, "--split-user-dirs=")
		case arg == "--include-tier1":
			isBool = true
			value = "true"
		case strings.HasPrefix(arg, "--include-tier1="):
			isBool = true
			value = strings.TrimPrefix(arg, "--include-tier1=")
		default:
			continue
		}

		switch {
		case arg == "--run-id" || strings.HasPrefix(arg, "--run-id="):
			if trimmed := strings.TrimSpace(value); trimmed != "" {
				opts.RunID = trimmed
			}
		case arg == "--chunk-concurrency" || strings.HasPrefix(arg, "--chunk-concurrency="):
			if n, err := strconv.Atoi(strings.TrimSpace(value)); err == nil && n > opts.ChunkConcurrency {
				opts.ChunkConcurrency = n
			}
		case arg == "--chunk-id" || strings.HasPrefix(arg, "--chunk-id="):
			if trimmed := strings.TrimSpace(value); trimmed != "" {
				opts.ChunkIDs = append(opts.ChunkIDs, trimmed)
			}
		case arg == "--root" || strings.HasPrefix(arg, "--root="):
			if trimmed := strings.TrimSpace(value); trimmed != "" {
				opts.Roots = append(opts.Roots, trimmed)
			}
		case isBool:
			parsed := strings.EqualFold(strings.TrimSpace(value), "true") ||
				strings.EqualFold(strings.TrimSpace(value), "1") ||
				strings.EqualFold(strings.TrimSpace(value), "yes")
			if arg == "--split-user-dirs" || strings.HasPrefix(arg, "--split-user-dirs=") {
				opts.SplitUserDirs = parsed
			} else {
				opts.IncludeTier1 = parsed
			}
		}
	}

	if opts.ChunkConcurrency < 1 {
		opts.ChunkConcurrency = 1
	}
	return opts
}

// ParseExcludeArgs extracts the operator-configured syft --exclude patterns
// from the 'collect_sbom' command args sent by the API dispatcher. Supports
// the repeatable spaced form ('--exclude', pattern) and the '=' form
// ('--exclude=pattern'); unrelated args (e.g. '--timeout-seconds') are
// ignored. Older dispatchers send no --exclude args and the collector keeps
// its compiled-in excludes (backward compatible wire protocol). Entries are
// returned as-is; validation happens per-pattern in ValidateExcludePattern
// (an invalid pattern must warn-and-skip, never abort the whole scan).
func ParseExcludeArgs(args []string) []string {
	var excludes []string
	for i, arg := range args {
		var value string
		switch {
		case arg == "--exclude":
			if i+1 >= len(args) {
				continue
			}
			value = args[i+1]
		case strings.HasPrefix(arg, "--exclude="):
			value = strings.TrimPrefix(arg, "--exclude=")
		default:
			continue
		}
		if strings.TrimSpace(value) != "" {
			excludes = append(excludes, value)
		}
	}
	return excludes
}

// ValidateExcludePattern normalizes and validates ONE operator-supplied syft
// --exclude pattern. syft resolves --exclude patterns RELATIVE TO THE SCAN
// ROOT and only accepts patterns starting with './', '*/', or '**/' (see
// unixExcludes' resolver comment); absolute paths, drive letters, and control
// characters are rejected by syft with "invalid exclusion pattern(s)" and
// abort the scan, so they are rejected here instead — the caller warns via a
// stderr frame and skips the pattern. Backslashes are converted to forward
// slashes because syft slash-normalizes every indexed path on all platforms.
func ValidateExcludePattern(pattern string) (string, error) {
	normalized := strings.TrimSpace(pattern)
	normalized = strings.ReplaceAll(normalized, `\`, `/`)

	if normalized == "" {
		return "", errors.New("pattern is empty")
	}
	if strings.Contains(normalized, ":") {
		return "", errors.New("pattern must not contain ':' (drive letters are not allowed; patterns are scan-root relative)")
	}
	if strings.ContainsFunc(normalized, func(r rune) bool { return r < 0x20 || r == 0x7f }) {
		return "", errors.New("pattern contains control characters")
	}
	if !strings.HasPrefix(normalized, "./") &&
		!strings.HasPrefix(normalized, "*/") &&
		!strings.HasPrefix(normalized, "**/") {
		return "", errors.New("pattern must start with './', '*/', or '**/' (syft resolver validation)")
	}
	return normalized, nil
}

// mergedExcludesWithDynamic builds the final syft --exclude list for one
// collection (returning the dynamic /proc/mounts subset separately so the agent
// can report it to the API via X-Syft-Dynamic-Excludes). Precedence order:
// static per-OS excludes, Linux dynamic mount excludes (/proc/mounts; no-op on
// other OSes), then validated operator-configured ExtraExcludes. Invalid extra
// patterns are reported through onFrame("stderr") and skipped WITHOUT aborting
// the scan; duplicates are removed while preserving first-seen order.
func (c *Collector) mergedExcludesWithDynamic(onFrame func(streamType, line string)) (merged []string, dynamic []string) {
	dynamic = DynamicMountExcludes(onFrame)
	merged = make([]string, 0, len(SelectExcludes(runtime.GOOS))+len(dynamic)+len(c.ExtraExcludes))
	seen := make(map[string]struct{}, len(merged))
	add := func(pattern string) {
		if pattern == "" {
			return
		}
		if _, dup := seen[pattern]; dup {
			return
		}
		seen[pattern] = struct{}{}
		merged = append(merged, pattern)
	}

	for _, pattern := range SelectExcludes(runtime.GOOS) {
		add(pattern)
	}
	for _, pattern := range dynamic {
		add(pattern)
	}
	for _, raw := range c.ExtraExcludes {
		pattern, err := ValidateExcludePattern(raw)
		if err != nil {
			if onFrame != nil {
				onFrame("stderr", fmt.Sprintf("[SBOM] Skipping invalid exclude pattern %q: %v", raw, err))
			}
			continue
		}
		add(pattern)
	}
	return merged, dynamic
}

// mergedExcludes preserves the existing helper signature for unit tests.
func (c *Collector) mergedExcludes(onFrame func(streamType, line string)) []string {
	merged, _ := c.mergedExcludesWithDynamic(onFrame)
	return merged
}

// formatDynamicExcludesHeader encodes dynamic mount excludes as a comma-joined
// header value capped at maxBytes (whole entries only, never mid-pattern).
func formatDynamicExcludesHeader(patterns []string, maxBytes int) string {
	if len(patterns) == 0 || maxBytes <= 0 {
		return ""
	}
	var b strings.Builder
	for _, p := range patterns {
		p = strings.TrimSpace(p)
		if p == "" || strings.ContainsAny(p, "\r\n,") {
			continue
		}
		sep := 0
		if b.Len() > 0 {
			sep = 1
		}
		if b.Len()+sep+len(p) > maxBytes {
			break
		}
		if sep == 1 {
			b.WriteByte(',')
		}
		b.WriteString(p)
	}
	return b.String()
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
	excludes, dynamicExcludes := c.mergedExcludesWithDynamic(onFrame)

	onFrame("stdout", fmt.Sprintf("[SBOM] Scanning %s (%d exclude patterns, %d dynamic mount excludes)...", source, len(excludes), len(dynamicExcludes)))

	tmpPath, rawBytes, compressedBytes, stderrText, err := c.scanToTempFile(
		ctx, syftPath, source, excludes, c.maxCompressedBytes(), onFrame)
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

	packageCount, err := c.uploadSBOMFile(ctx, tmpPath, compressedBytes, syftVersion, dynamicExcludes, onFrame)
	if err != nil {
		return nil, err
	}

	result := &Result{
		SyftVersion:       syftVersion,
		CompressedBytes:   compressedBytes,
		UncompressedBytes: rawBytes,
		PackageCount:      packageCount,
		DynamicExcludes:   dynamicExcludes,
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
// about what syft was doing when the deadline hit — the tail does. When the
// slice would start mid-line, it advances past the first newline WITHIN the
// tail so diagnostics never begin with a truncated word (the frozen-tail
// screenshots showed fragments like "ount/sessions/..." and
// "emini: Access is denied.").
func tailForError(s string, max int) string {
	if len(s) <= max {
		return s
	}
	tail := s[len(s)-max:]
	// Skip a leading partial line when a complete one follows inside the tail.
	// (A trailing newline means the last line is complete: keep the full tail.)
	if idx := strings.IndexByte(tail, '\n'); idx >= 0 && idx+1 < len(tail) {
		tail = tail[idx+1:]
	}
	return tail
}

// tailBufferSize is the fixed capacity of the stderr tail ring buffer: enough
// to retain the most recent syft WARN/progress lines for timeout diagnostics
// without unbounded memory use on chatty scans.
const tailBufferSize = 64 * 1024

// tailBuffer is a fixed-capacity io.Writer retaining the MOST RECENT capacity
// bytes written to it. Write always reports len(p) consumed (never a short
// write or error), so io.Copy drains a process pipe continuously to EOF.
//
// This fixes the stderr pipe deadlock that froze SBOM collection on
// CHLOES-LAPTOP and kube-host-02: the old drain
// (`io.ReadAll(io.LimitReader(stderr, 64*1024))`) stopped reading once syft
// emitted 64 KiB of 'WARN unable to access path=...' lines; the goroutine
// exited, the OS pipe buffer filled, and syft blocked on its stderr write
// until the scan timeout fired — while the retained "diagnostic tail" froze
// mid-line at whatever the 64 KiB cut happened to be.
type tailBuffer struct {
	buf   []byte // fixed capacity ring
	start int    // index of the oldest retained byte
	count int    // bytes currently retained (<= len(buf))
}

func newTailBuffer(capacity int) *tailBuffer {
	return &tailBuffer{buf: make([]byte, capacity)}
}

// Write stores p (or its final capacity bytes) and always consumes all of p.
func (tb *tailBuffer) Write(p []byte) (int, error) {
	if len(p) == 0 {
		return 0, nil
	}
	capacity := len(tb.buf)
	if len(p) >= capacity {
		// Whole input (or larger): retain only its final capacity bytes.
		copy(tb.buf, p[len(p)-capacity:])
		tb.start = 0
		tb.count = capacity
		return len(p), nil
	}

	// Write just past the retained data, wrapping around the ring end.
	writePos := (tb.start + tb.count) % capacity
	if space := capacity - writePos; len(p) <= space {
		copy(tb.buf[writePos:], p)
	} else {
		copy(tb.buf[writePos:], p[:space])
		copy(tb.buf, p[space:])
	}

	tb.count += len(p)
	if tb.count > capacity {
		// Drop the oldest bytes to stay within capacity.
		drop := tb.count - capacity
		tb.start = (tb.start + drop) % capacity
		tb.count = capacity
	}
	return len(p), nil
}

// String returns the retained bytes in write order.
func (tb *tailBuffer) String() string {
	if tb.count == 0 {
		return ""
	}
	if tb.start+tb.count <= len(tb.buf) {
		return string(tb.buf[tb.start : tb.start+tb.count])
	}
	out := make([]byte, 0, tb.count)
	out = append(out, tb.buf[tb.start:]...)
	out = append(out, tb.buf[:tb.count-(len(tb.buf)-tb.start)]...)
	return string(out)
}

// errCompressedSizeLimitExceeded is returned by limitedWriter once the gzipped
// SBOM output passes the phase-1 cap.
var errCompressedSizeLimitExceeded = errors.New("compressed SBOM payload exceeds size cap")

// limitedWriter fails writes that would push the total past limit bytes.
type limitedWriter struct {
	w    io.Writer
	left int64
	err  error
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
	onFrame func(streamType, line string),
) (tmpPath string, rawBytes, compressedBytes int64, stderrText string, err error) {
	scanCtx := ctx
	var cancel context.CancelFunc
	if !c.NoDeadline {
		scanCtx, cancel = context.WithTimeout(ctx, c.timeout())
		defer cancel()
	}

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
	// Suppress syft's outbound update check (see detectVersionAtPath) and skip
	// expensive full-file metadata/digest hashing during directory indexing.
	cmd.Env = append(os.Environ(),
		"SYFT_CHECK_FOR_APP_UPDATE=false",
		"SYFT_FILE_METADATA_SELECTION=none",
	)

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

	// Drain stderr CONTINUOUSLY into a fixed-capacity tail ring buffer so syft
	// never blocks on a full OS pipe buffer (see tailBuffer's doc comment: the
	// old bounded LimitReader drain stopped at 64 KiB and deadlocked syft on
	// chatty WARN output). io.Copy reads to EOF; tailBuffer.Write always
	// consumes everything, so the pipe can never fill.
	stderrDone := make(chan string, 1)
	go func() {
		tb := newTailBuffer(tailBufferSize)
		_, _ = io.Copy(tb, stderr)
		stderrDone <- strings.TrimSpace(tb.String())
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

	// Emit periodic liveness lines while syft indexes so operators can tell an
	// active scan from a dead/orphaned job in the live job console.
	progressDone := make(chan struct{})
	progressStopped := make(chan struct{})
	go func() {
		defer close(progressStopped)
		if onFrame == nil || scanProgressInterval <= 0 {
			return
		}
		ticker := time.NewTicker(scanProgressInterval)
		defer ticker.Stop()
		for {
			select {
			case <-progressDone:
				return
			case <-scanCtx.Done():
				return
			case <-ticker.C:
				elapsed := time.Since(scanStarted).Round(time.Second)
				onFrame("stdout", fmt.Sprintf("[SBOM] Scan still running (elapsed %s, %d compressed bytes)...", elapsed, atomicCount(compressedCounter)))
			}
		}
	}()

	// Join both pipe readers BEFORE cmd.Wait() so Wait's pipe cleanup can never
	// truncate a concurrent read (deterministic stderr capture for diagnostics).
	streamErr := <-streamDone
	stderrText = <-stderrDone
	waitErr := cmd.Wait()
	close(progressDone)
	<-progressStopped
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
		budget := c.timeout()
		if c.NoDeadline {
			budget = 0
		}
		msg := fmt.Sprintf("syft scan timed out after %s (elapsed %s)", budget, elapsed)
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
	dynamicExcludes []string,
	onFrame func(streamType, line string),
) (int, error) {
	endpoint := fmt.Sprintf("%s/api/v1/agents/%s/sbom",
		strings.TrimRight(c.APIBaseURL, "/"),
		url.PathEscape(c.NodeID))

	client := c.httpClient()
	maxAttempts := c.maxUploadAttempts()
	dynamicHeader := formatDynamicExcludesHeader(dynamicExcludes, maxDynamicExcludesHeaderBytes)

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
		if dynamicHeader != "" {
			req.Header.Set("X-Syft-Dynamic-Excludes", dynamicHeader)
		}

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
	atomic.AddInt64(&w.count, int64(len(p)))
	return len(p), nil
}

func atomicCount(c *byteCounter) int64 {
	return atomic.LoadInt64(&c.count)
}
