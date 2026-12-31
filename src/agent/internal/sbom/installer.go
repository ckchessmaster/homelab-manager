// Auto-provisioning of the syft companion binary for SBOM collection.
//
// The agent binary itself stays tiny (no archive/tar or archive/zip bloat):
// syft is fetched as a RAW executable from the ControlPlane API
// (GET /api/v1/agents/tools/syft/{arch}), which downloads, checksum-verifies,
// and caches the pinned anchore/syft release centrally. Managed hosts therefore
// never need direct internet egress to github.com, and the outbound-only
// invariant is preserved (this is strictly an outbound HTTPS fetch).
//
// Security posture (fail closed):
//   - The X-Syft-Sha256 response header is REQUIRED; a missing/malformed header
//     aborts the install.
//   - The downloaded bytes are hashed while streaming and compared in constant
//     time against the header; a mismatch deletes the temp file and errors.
//   - Installation is atomic (temp file + rename) and serialized by a package
//     mutex so concurrent collect_sbom runs never race writing the binary.
package sbom

import (
	"context"
	"crypto/sha256"
	"crypto/subtle"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"sync"
)

// installMu serializes auto-install attempts across concurrent collect_sbom
// invocations on the same host (single writer for the syft binary).
var installMu sync.Mutex

// CanonicalArch maps the agent's GOOS/GOARCH to the canonical architecture key
// used by the ControlPlane API tool-distribution endpoint. Supported release
// architectures: linux/amd64, linux/arm64, windows/amd64.
func CanonicalArch(goos, goarch string) (string, error) {
	switch {
	case goos == "linux" && goarch == "amd64":
		return "linux-amd64", nil
	case goos == "linux" && goarch == "arm64":
		return "linux-arm64", nil
	case goos == "windows" && goarch == "amd64":
		return "windows-amd64", nil
	default:
		return "", fmt.Errorf("no syft companion binary published for %s/%s", goos, goarch)
	}
}

// SyftBinaryName returns the syft executable name for the platform.
func SyftBinaryName(goos string) string {
	if goos == "windows" {
		return "syft.exe"
	}
	return "syft"
}

// CandidatePaths returns the ordered search path for an existing syft binary:
//  1. a sidecar binary next to the agent executable (installed by
//     install-agent.sh / install-agent.ps1 or a previous auto-install),
//  2. whatever `syft` resolves to on PATH (LookPath also matches syft.exe on
//     Windows via PATHEXT),
//  3. /usr/local/bin/syft on Unix — systemd units often run with a minimal PATH
//     that omits /usr/local/bin.
func CandidatePaths(exeDir, goos string) []string {
	binName := SyftBinaryName(goos)
	var paths []string
	if strings.TrimSpace(exeDir) != "" {
		paths = append(paths, filepath.Join(exeDir, binName))
	}
	if p, err := exec.LookPath(binName); err == nil && p != "" {
		paths = append(paths, p)
	}
	if goos != "windows" {
		paths = append(paths, "/usr/local/bin/syft")
	}
	return paths
}

// isExecutableFile reports whether path exists and is a non-empty regular file.
func isExecutableFile(path string) bool {
	info, err := os.Stat(path)
	return err == nil && !info.IsDir() && info.Size() > 0
}

// isWritableDir reports whether a temporary file can be created in dir.
func isWritableDir(dir string) bool {
	if dir == "" {
		return false
	}
	f, err := os.CreateTemp(dir, ".cp-syft-probe-*")
	if err != nil {
		return false
	}
	name := f.Name()
	_ = f.Close()
	_ = os.Remove(name)
	return true
}

// fallbackInstallDir returns a per-user directory used when the agent's own
// executable directory is not writable (e.g. a non-root service user with a
// root-owned install dir).
func fallbackInstallDir() string {
	if base, err := os.UserConfigDir(); err == nil && base != "" {
		dir := filepath.Join(base, "controlplane", "sbom")
		if err := os.MkdirAll(dir, 0o755); err == nil {
			return dir
		}
	}
	return os.TempDir()
}

// InstallFromAPI downloads the syft companion binary for arch from the
// ControlPlane API, verifies its SHA-256 against the X-Syft-Sha256 response
// header (fail closed when the header is missing or the digest mismatches),
// and atomically installs it into targetDir (falling back to a writable
// per-user data dir when targetDir is not writable). Returns the final binary
// path. Progress is reported through onFrame (may be nil).
func InstallFromAPI(
	ctx context.Context,
	client *http.Client,
	apiBaseURL string,
	arch string,
	token string,
	targetDir string,
	onFrame func(streamType, line string),
) (string, error) {
	installMu.Lock()
	defer installMu.Unlock()

	goos := runtime.GOOS
	binName := SyftBinaryName(goos)
	finalPath := filepath.Join(targetDir, binName)

	// A concurrent collector (serialized by installMu) may have just installed it.
	if isExecutableFile(finalPath) {
		return finalPath, nil
	}

	endpoint := fmt.Sprintf("%s/api/v1/agents/tools/syft/%s",
		strings.TrimRight(apiBaseURL, "/"), arch)

	if onFrame != nil {
		onFrame("stdout", fmt.Sprintf("[SBOM] syft not found; downloading %s from ControlPlane API...", arch))
	}

	req, err := http.NewRequestWithContext(ctx, http.MethodGet, endpoint, nil)
	if err != nil {
		return "", fmt.Errorf("failed to build syft download request: %w", err)
	}
	if strings.TrimSpace(token) != "" {
		req.Header.Set("Authorization", "Bearer "+token)
	}

	resp, err := client.Do(req)
	if err != nil {
		return "", fmt.Errorf("failed to download syft from %s: %w", endpoint, err)
	}
	defer resp.Body.Close()

	if resp.StatusCode != http.StatusOK {
		body, _ := io.ReadAll(io.LimitReader(resp.Body, 4096))
		return "", fmt.Errorf("syft download failed: API returned HTTP %d: %s",
			resp.StatusCode, strings.TrimSpace(string(body)))
	}

	expectedSHA := strings.ToLower(strings.TrimSpace(resp.Header.Get("X-Syft-Sha256")))
	if len(expectedSHA) != 64 || !isHex(expectedSHA) {
		// Fail closed: without a verifiable digest we must not execute the payload.
		return "", errors.New("syft download rejected: API response is missing a valid X-Syft-Sha256 header")
	}
	version := strings.TrimSpace(resp.Header.Get("X-Syft-Version"))

	// Stream to a temp file in the install directory, hashing while writing.
	workDir := targetDir
	if !isWritableDir(workDir) {
		workDir = fallbackInstallDir()
	}

	tempFile, err := os.CreateTemp(workDir, ".syft-download-*")
	if err != nil {
		return "", fmt.Errorf("failed to create temp file for syft download: %w", err)
	}
	tempPath := tempFile.Name()
	cleanup := true
	defer func() {
		if cleanup {
			_ = os.Remove(tempPath)
		}
	}()

	hasher := sha256.New()
	written, copyErr := io.Copy(io.MultiWriter(tempFile, hasher), resp.Body)
	closeErr := tempFile.Close()
	if copyErr != nil {
		return "", fmt.Errorf("failed to download syft body: %w", copyErr)
	}
	if closeErr != nil {
		return "", fmt.Errorf("failed to finalize syft download: %w", closeErr)
	}
	if written == 0 {
		return "", errors.New("syft download rejected: API returned an empty body")
	}

	actualSHA := hex.EncodeToString(hasher.Sum(nil))
	if subtle.ConstantTimeCompare([]byte(expectedSHA), []byte(actualSHA)) != 1 {
		return "", fmt.Errorf("syft download rejected: SHA-256 mismatch (expected %s, got %s)", expectedSHA, actualSHA)
	}

	if version != "" && onFrame != nil {
		onFrame("stdout", fmt.Sprintf("[SBOM] Downloaded syft %s and verified SHA-256 (%d bytes).", version, written))
	}

	// Executable bit on Unix; atomic rename into place.
	if goos != "windows" {
		if err := os.Chmod(tempPath, 0o755); err != nil {
			return "", fmt.Errorf("failed to set executable mode on syft: %w", err)
		}
	}

	if goos == "windows" {
		// Windows refuses to rename over an existing file; clear it first
		// (best effort — a running syft process would keep the old inode anyway).
		_ = os.Remove(finalPath)
	}

	if err := os.Rename(tempPath, finalPath); err != nil {
		// Cross-device fallback: copy+remove when temp and final dirs differ.
		if copyErr := copyFilePermissions(tempPath, finalPath); copyErr != nil {
			return "", fmt.Errorf("failed to install syft to %s: %w", finalPath, err)
		}
	}
	cleanup = false

	if goos != "windows" {
		// Ensure the installed file keeps 0755 even after a copy fallback.
		_ = os.Chmod(finalPath, 0o755)
	}

	if onFrame != nil {
		onFrame("stdout", fmt.Sprintf("[SBOM] Verified SHA-256 and installed syft to %s", finalPath))
	}

	return finalPath, nil
}

// copyFilePermissions copies src to dst (used when an atomic rename is not
// possible across directories). The destination mode is fixed by the caller.
func copyFilePermissions(src, dst string) error {
	in, err := os.Open(src)
	if err != nil {
		return err
	}
	defer in.Close()

	out, err := os.OpenFile(dst, os.O_WRONLY|os.O_CREATE|os.O_TRUNC, 0o755)
	if err != nil {
		return err
	}
	if _, err := io.Copy(out, in); err != nil {
		_ = out.Close()
		return err
	}
	return out.Close()
}

func isHex(s string) bool {
	for _, c := range s {
		if !((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')) {
			return false
		}
	}
	return len(s) > 0
}
