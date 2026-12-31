package sbom

import (
	"fmt"
	"os"
	"path/filepath"
	"runtime"
	"strings"
)

// Dedicated scratch directory for chunked SBOM collection.
//
// syft spawns helper processes and writes scratch files while indexing; on
// Windows those land in %TEMP% by default, which Defender real-time protection
// scans on every write (and which homelab hosts often cannot write to under a
// service account). The agent therefore pins syft's scratch space to a
// dedicated directory:
//
//   - Windows: %ProgramData%\ControlPlaneAgent\tmp (the installer's
//     -ExcludeTempDirFromDefender switch can exclude exactly this dir)
//   - Linux:   /var/lib/controlplane-agent/tmp
//
// with a per-user fallback under os.TempDir() when the dedicated location is
// not writable. TMP/TEMP/TMPDIR are set on the syft subprocess so every
// scratch file stays inside it. The directory is cleaned per chunk (defer).

// ScratchDirFor returns the dedicated scratch directory for the platform.
func ScratchDirFor(goos string) string {
	if goos == "windows" {
		if programData := strings.TrimSpace(os.Getenv("ProgramData")); programData != "" {
			return filepath.Join(programData, "ControlPlaneAgent", "tmp")
		}
		return filepath.Join(os.TempDir(), "controlplane-agent-tmp")
	}
	return "/var/lib/controlplane-agent/tmp"
}

// FallbackScratchDir returns the per-user fallback scratch directory used when
// the dedicated location is not writable.
func FallbackScratchDir() string {
	return filepath.Join(os.TempDir(), "controlplane-agent-tmp")
}

// EnsureScratchDir creates the dedicated scratch directory (or its writable
// fallback) and returns its absolute path. It never fails the caller: when
// nothing is writable, os.TempDir() itself is returned and the caller proceeds
// with the system temp directory.
func EnsureScratchDir() string {
	candidates := []string{ScratchDirFor(runtime.GOOS)}
	if fallback := FallbackScratchDir(); fallback != candidates[0] {
		candidates = append(candidates, fallback)
	}
	candidates = append(candidates, os.TempDir())

	for _, candidate := range candidates {
		if candidate == "" {
			continue
		}
		if err := os.MkdirAll(candidate, 0o755); err != nil {
			continue
		}
		if isWritableDir(candidate) {
			return candidate
		}
	}
	return os.TempDir()
}

// scratchSubdirForChunk creates a per-chunk subdirectory inside the scratch
// dir (cleaned by the caller with defer os.RemoveAll). The returned path is
// used as TMP/TEMP/TMPDIR for the syft subprocess.
func scratchSubdirForChunk(scratchDir, chunkID string) (string, error) {
	dir := filepath.Join(scratchDir, "chunk-"+chunkSlug(chunkID))
	if err := os.MkdirAll(dir, 0o755); err != nil {
		return "", fmt.Errorf("failed to create chunk scratch dir %s: %w", dir, err)
	}
	return dir, nil
}

// syftScratchEnv returns the environment additions pinning syft's scratch
// files into dir (TMP/TEMP/TMPDIR on Windows, TMPDIR/TMP on Unix; all three
// are set on every platform so neither naming convention is missed).
func syftScratchEnv(dir string) []string {
	return []string{
		"TMP=" + dir,
		"TEMP=" + dir,
		"TMPDIR=" + dir,
	}
}
