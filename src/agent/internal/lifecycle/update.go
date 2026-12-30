package lifecycle

import (
	"context"
	"crypto/tls"
	"fmt"
	"io"
	"log"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"runtime"
	"strconv"
	"strings"
	"time"
)

// UpdateCommencingMessage is sent when the agent starts downloading the update binary.
type UpdateCommencingMessage struct {
	Type          string `json:"type"`
	NodeID        string `json:"nodeId"`
	JobID         string `json:"jobId"`
	TargetVersion string `json:"targetVersion"`
	Timestamp     string `json:"timestamp"`
}

// UpdateAppliedMessage is sent when the binary is verified and replaced on disk before restart.
type UpdateAppliedMessage struct {
	Type          string `json:"type"`
	NodeID        string `json:"nodeId"`
	JobID         string `json:"jobId"`
	TargetVersion string `json:"targetVersion"`
	Success       bool   `json:"success"`
	Error         string `json:"error,omitempty"`
	Timestamp     string `json:"timestamp"`
}

// PerformSelfUpdate downloads the new binary, validates it, atomically replaces the running executable,
// notifies the server, and restarts the agent service.
func PerformSelfUpdate(
	ctx context.Context,
	jobID string,
	nodeID string,
	downloadURL string,
	targetVersion string,
	currentVersion string,
	token string,
	insecure bool,
	writeJSON func(interface{}) error,
) error {
	log.Printf("[Agent] Self-update initiated for Job %s (Current: %s, Target: %s, URL: %s)...", jobID, currentVersion, targetVersion, downloadURL)

	// Hard-block downgrades and same-version reinstalls before any network request.
	if cmp, ok := compareSemver(currentVersion, targetVersion); ok && cmp >= 0 {
		msg := fmt.Sprintf("refusing to downgrade or reinstall: current v%s >= target v%s", strings.TrimPrefix(strings.TrimSpace(currentVersion), "v"), strings.TrimPrefix(strings.TrimSpace(targetVersion), "v"))
		return failUpdate(writeJSON, nodeID, jobID, targetVersion, fmt.Errorf("%s", msg))
	}

	_ = writeJSON(UpdateCommencingMessage{
		Type:          "UPDATE_COMMENCING",
		NodeID:        nodeID,
		JobID:         jobID,
		TargetVersion: targetVersion,
		Timestamp:     time.Now().UTC().Format(time.RFC3339),
	})

	tempBinaryPath := filepath.Join(os.TempDir(), fmt.Sprintf("controlplane-agent-%d.tmp", time.Now().UnixNano()))
	defer os.Remove(tempBinaryPath)

	// 1. Download updated binary
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, downloadURL, nil)
	if err != nil {
		return failUpdate(writeJSON, nodeID, jobID, targetVersion, fmt.Errorf("failed to create download request: %w", err))
	}

	if token != "" {
		req.Header.Set("X-ControlPlane-Key", token)
		req.Header.Set("Authorization", "Bearer "+token)
	}

	tr := &http.Transport{}
	if insecure {
		tr.TLSClientConfig = &tls.Config{InsecureSkipVerify: true}
	}
	client := &http.Client{
		Transport: tr,
		Timeout:   5 * time.Minute,
	}
	resp, err := client.Do(req)
	if err != nil {
		return failUpdate(writeJSON, nodeID, jobID, targetVersion, fmt.Errorf("download request failed: %w", err))
	}
	defer resp.Body.Close()

	if resp.StatusCode != http.StatusOK {
		return failUpdate(writeJSON, nodeID, jobID, targetVersion, fmt.Errorf("download server returned HTTP %d", resp.StatusCode))
	}

	out, err := os.OpenFile(tempBinaryPath, os.O_CREATE|os.O_WRONLY|os.O_TRUNC, 0755)
	if err != nil {
		return failUpdate(writeJSON, nodeID, jobID, targetVersion, fmt.Errorf("failed to create temp file: %w", err))
	}

	if _, err := io.Copy(out, resp.Body); err != nil {
		out.Close()
		return failUpdate(writeJSON, nodeID, jobID, targetVersion, fmt.Errorf("failed writing downloaded binary: %w", err))
	}
	out.Close()

	// Ensure executable permissions
	if err := os.Chmod(tempBinaryPath, 0755); err != nil {
		return failUpdate(writeJSON, nodeID, jobID, targetVersion, fmt.Errorf("failed chmod on temp binary: %w", err))
	}

	// 2. Pre-flight sanity check on the downloaded binary
	testCmd := exec.CommandContext(ctx, tempBinaryPath, "-test-metrics")
	if output, err := testCmd.CombinedOutput(); err != nil {
		return failUpdate(writeJSON, nodeID, jobID, targetVersion, fmt.Errorf("pre-flight sanity check failed on new binary: %w (output: %s)", err, string(output)))
	}
	log.Printf("[Agent] Pre-flight verification succeeded on updated binary.")

	// 3. Locate target executable path
	currentExe, err := os.Executable()
	if err != nil {
		return failUpdate(writeJSON, nodeID, jobID, targetVersion, fmt.Errorf("could not determine current executable path: %w", err))
	}

	if resolved, err := filepath.EvalSymlinks(currentExe); err == nil {
		currentExe = resolved
	}

	// 4. Atomically replace executable on disk
	log.Printf("[Agent] Replacing %s with updated binary...", currentExe)
	if err := replaceExecutable(tempBinaryPath, currentExe); err != nil {
		return failUpdate(writeJSON, nodeID, jobID, targetVersion, fmt.Errorf("atomic binary replacement failed: %w", err))
	}

	log.Printf("[Agent] Successfully installed agent %s to %s.", targetVersion, currentExe)

	// 5. Notify server of successful update
	_ = writeJSON(UpdateAppliedMessage{
		Type:          "UPDATE_APPLIED",
		NodeID:        nodeID,
		JobID:         jobID,
		TargetVersion: targetVersion,
		Success:       true,
		Timestamp:     time.Now().UTC().Format(time.RFC3339),
	})

	// Wait 300ms for websocket frame flush
	time.Sleep(300 * time.Millisecond)

	// 6. Trigger service restart
	go func() {
		time.Sleep(200 * time.Millisecond)
		var restartCmd *exec.Cmd
		if runtime.GOOS == "windows" {
			restartCmd = exec.Command("powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", "Restart-Service ControlPlaneAgent")
		} else {
			restartCmd = exec.Command("systemctl", "restart", "controlplane-agent")
		}
		if err := restartCmd.Start(); err != nil {
			log.Printf("[Agent] Service restart failed (%v), terminating process for supervisor restart...", err)
			os.Exit(0)
		}
	}()

	return nil
}

func replaceExecutable(src, dst string) error {
	if runtime.GOOS == "windows" {
		oldPath := dst + ".old"
		_ = os.Remove(oldPath) // remove previous old if exists
		if err := os.Rename(dst, oldPath); err != nil && !os.IsNotExist(err) {
			log.Printf("[Agent] Warning: could not rename running exe: %v", err)
		}
		if err := os.Rename(src, dst); err == nil {
			return nil
		}
		return copyFile(src, dst)
	}

	// First attempt atomic rename
	err := os.Rename(src, dst)
	if err == nil {
		return nil
	}

	// Fallback to mv -f if across filesystems or ETXTBSY on rename
	cmd := exec.Command("mv", "-f", src, dst)
	if output, err := cmd.CombinedOutput(); err != nil {
		return fmt.Errorf("mv -f failed: %w (output: %s)", err, string(output))
	}

	return nil
}

func copyFile(src, dst string) error {
	in, err := os.Open(src)
	if err != nil {
		return err
	}
	defer in.Close()

	out, err := os.OpenFile(dst, os.O_RDWR|os.O_CREATE|os.O_TRUNC, 0755)
	if err != nil {
		return err
	}
	defer out.Close()

	_, err = io.Copy(out, in)
	return err
}

func failUpdate(writeJSON func(interface{}) error, nodeID, jobID, targetVersion string, err error) error {
	log.Printf("[Agent] Self-update failed: %v", err)
	_ = writeJSON(UpdateAppliedMessage{
		Type:          "UPDATE_APPLIED",
		NodeID:        nodeID,
		JobID:         jobID,
		TargetVersion: targetVersion,
		Success:       false,
		Error:         err.Error(),
		Timestamp:     time.Now().UTC().Format(time.RFC3339),
	})
	return err
}

type semVersion struct {
	major      int
	minor      int
	patch      int
	revision   int // optional 4th numeric segment (0 when absent); participates in ordering
	prerelease string
}

func parseSemver(raw string) (semVersion, bool) {
	s := strings.TrimSpace(raw)
	if s == "" {
		return semVersion{}, false
	}
	if strings.HasPrefix(s, "v") || strings.HasPrefix(s, "V") {
		s = s[1:]
	}
	if idx := strings.IndexByte(s, '+'); idx >= 0 {
		s = s[:idx]
	}
	var prerelease string
	if idx := strings.IndexByte(s, '-'); idx >= 0 {
		prerelease = s[idx+1:]
		if prerelease == "" {
			return semVersion{}, false
		}
		s = s[:idx]
	}
	parts := strings.Split(s, ".")
	if len(parts) < 3 || len(parts) > 4 {
		return semVersion{}, false
	}
	major, err := strconv.Atoi(parts[0])
	if err != nil || major < 0 {
		return semVersion{}, false
	}
	minor, err := strconv.Atoi(parts[1])
	if err != nil || minor < 0 {
		return semVersion{}, false
	}
	patch, err := strconv.Atoi(parts[2])
	if err != nil || patch < 0 {
		return semVersion{}, false
	}
	revision := 0
	if len(parts) == 4 {
		rev, err := strconv.Atoi(parts[3])
		if err != nil || rev < 0 {
			return semVersion{}, false
		}
		revision = rev
	}
	return semVersion{major: major, minor: minor, patch: patch, revision: revision, prerelease: prerelease}, true
}

// compareSemver returns (-1, true) if a < b, (0, true) if a == b, (1, true) if a > b,
// or (0, false) if either string is not valid SemVer.
func compareSemver(a, b string) (int, bool) {
	la, ok := parseSemver(a)
	if !ok {
		return 0, false
	}
	rb, ok := parseSemver(b)
	if !ok {
		return 0, false
	}
	if la.major != rb.major {
		if la.major < rb.major {
			return -1, true
		}
		return 1, true
	}
	if la.minor != rb.minor {
		if la.minor < rb.minor {
			return -1, true
		}
		return 1, true
	}
	if la.patch != rb.patch {
		if la.patch < rb.patch {
			return -1, true
		}
		return 1, true
	}
	if la.revision != rb.revision {
		if la.revision < rb.revision {
			return -1, true
		}
		return 1, true
	}
	if la.prerelease == "" && rb.prerelease == "" {
		return 0, true
	}
	if la.prerelease == "" {
		return 1, true
	}
	if rb.prerelease == "" {
		return -1, true
	}
	lIds := strings.Split(la.prerelease, ".")
	rIds := strings.Split(rb.prerelease, ".")
	n := len(lIds)
	if len(rIds) < n {
		n = len(rIds)
	}
	for i := 0; i < n; i++ {
		lNum, lErr := strconv.ParseInt(lIds[i], 10, 64)
		rNum, rErr := strconv.ParseInt(rIds[i], 10, 64)
		switch {
		case lErr == nil && rErr == nil:
			if lNum != rNum {
				if lNum < rNum {
					return -1, true
				}
				return 1, true
			}
		case lErr == nil:
			return -1, true
		case rErr == nil:
			return 1, true
		default:
			if lIds[i] != rIds[i] {
				if lIds[i] < rIds[i] {
					return -1, true
				}
				return 1, true
			}
		}
	}
	if len(lIds) < len(rIds) {
		return -1, true
	}
	if len(lIds) > len(rIds) {
		return 1, true
	}
	return 0, true
}
