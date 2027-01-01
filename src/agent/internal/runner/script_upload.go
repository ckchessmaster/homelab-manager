package runner

import (
	"compress/gzip"
	"context"
	"crypto/sha256"
	"crypto/tls"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"log"
	"mime/multipart"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"time"
)

const (
	// Job-dir markers controlling the log upload watcher lifecycle.
	scriptUploadMarker       = "logs_uploaded"
	scriptUploadFailedMarker = "upload_failed"

	// Bounded retries for transient failures (network errors, HTTP 5xx, 408, 429).
	// 4xx rejections (e.g. 401 stale node token) are permanent: the logs stay
	// on disk for CleanupOldJobs and the failure marker prevents retry storms.
	scriptUploadMaxAttempts = 5
)

// How often the watcher checks for job convergence while waiting (var so
// tests can shorten it).
var scriptUploadPollInterval = 3 * time.Second

var scriptUploadBackoff = []time.Duration{
	5 * time.Second,
	15 * time.Second,
	30 * time.Second,
	60 * time.Second,
	120 * time.Second,
}

// uploadError distinguishes HTTP rejections (permanent vs transient by status)
// from transport errors (always transient).
type uploadError struct {
	StatusCode int
	Err        error
}

func (e *uploadError) Error() string {
	if e.Err != nil {
		return fmt.Sprintf("HTTP %d: %v", e.StatusCode, e.Err)
	}
	return fmt.Sprintf("HTTP %d", e.StatusCode)
}

func isPermanentUploadError(err error) bool {
	var ue *uploadError
	if errors.As(err, &ue) {
		return ue.StatusCode >= 400 && ue.StatusCode < 500 && ue.StatusCode != 408 && ue.StatusCode != 429
	}
	return false
}

// ScriptLogUploader watches remediation script jobs until they converge, then
// gzips their FULL stdout.log/stderr.log and POSTs them (multipart, bearer
// agent credential) to the backend archive endpoint
// (POST /api/v1/agents/{hostId}/script-runs/{runHostId}/logs). Both the gzip
// compression and the multipart body are streamed through an io.Pipe so RSS
// stays far below the 10MB idle budget regardless of log size.
type ScriptLogUploader struct {
	Runner     *DetachedRunner
	APIBaseURL string
	NodeID     string
	Token      string
	Insecure   bool
	Client     *http.Client
}

// NewScriptLogUploader creates the uploader. apiBaseURL is the backend base
// URL the agent derives from its hub URL (same derivation as the SBOM/inventory
// uploads); nodeID/token are the agent's existing credentials.
func NewScriptLogUploader(detachedRunner *DetachedRunner, apiBaseURL, nodeID, token string, insecure bool) *ScriptLogUploader {
	return &ScriptLogUploader{
		Runner:     detachedRunner,
		APIBaseURL: apiBaseURL,
		NodeID:     nodeID,
		Token:      token,
		Insecure:   insecure,
	}
}

func (u *ScriptLogUploader) httpClient() *http.Client {
	if u.Client != nil {
		return u.Client
	}
	transport := &http.Transport{}
	if u.Insecure {
		transport.TLSClientConfig = &tls.Config{InsecureSkipVerify: true}
	}
	return &http.Client{Transport: transport, Timeout: 10 * time.Minute}
}

// resolveUploadURL returns the backend archive endpoint for the job: the
// explicit UploadLogURL when provided, else the deterministic path derived
// from HostID/RunHostID (empty when either is missing).
func (u *ScriptLogUploader) resolveUploadURL(meta *DetachedJobMeta) string {
	if meta == nil {
		return ""
	}
	if explicit := strings.TrimSpace(meta.UploadLogURL); explicit != "" {
		return explicit
	}
	if meta.HostID == "" || meta.RunHostID == "" || u.APIBaseURL == "" {
		return ""
	}
	return strings.TrimRight(u.APIBaseURL, "/") +
		"/api/v1/agents/" + meta.HostID +
		"/script-runs/" + meta.RunHostID + "/logs"
}

func (u *ScriptLogUploader) jobDirFor(jobID string) (string, error) {
	if u.Runner == nil {
		return "", errors.New("no detached runner configured")
	}
	sanitizedID, err := sanitizeJobID(jobID)
	if err != nil {
		return "", err
	}
	return resolveJobDir(u.Runner.baseDir(), sanitizedID)
}

// WatchAndUpload waits for the script job to converge (exit_code written, or
// cancelled marker + process tree dead), then gzips and uploads the full logs.
// The wait is bounded by TimeoutSeconds + 30m (minimum 15m) so a stuck job can
// never leak a goroutine; abandoned logs remain on disk for CleanupOldJobs.
func (u *ScriptLogUploader) WatchAndUpload(ctx context.Context, jobID string) {
	jobDir, err := u.jobDirFor(jobID)
	if err != nil {
		log.Printf("[Agent] Log upload watcher: cannot resolve job dir for %s: %v", jobID, err)
		return
	}

	metaPath := filepath.Join(jobDir, "meta.json")

	// The meta.json is written by StartScript before this watcher is spawned;
	// retry briefly for filesystem-latency safety.
	var meta *DetachedJobMeta
	for attempt := 0; attempt < 3; attempt++ {
		meta, err = readMeta(metaPath)
		if err == nil {
			break
		}
		select {
		case <-ctx.Done():
			return
		case <-time.After(time.Second):
		}
	}
	if meta == nil {
		log.Printf("[Agent] Log upload watcher: job %s has no meta.json; skipping upload", jobID)
		return
	}

	if u.resolveUploadURL(meta) == "" {
		// Not a remediation script job with a destination (legacy detached
		// jobs): nothing to do.
		return
	}

	timeout := time.Duration(meta.TimeoutSeconds) * time.Second
	budget := timeout + 30*time.Minute
	if budget < 15*time.Minute {
		budget = 15 * time.Minute
	}
	deadline := time.Now().Add(budget)

	for {
		if ctx.Err() != nil {
			return
		}

		current, err := readMeta(metaPath)
		if err != nil {
			// Job directory removed (cleanup): nothing left to upload.
			return
		}
		meta = current

		if fileExists(filepath.Join(jobDir, scriptUploadMarker)) ||
			fileExists(filepath.Join(jobDir, scriptUploadFailedMarker)) {
			return
		}

		if fileExists(filepath.Join(jobDir, "exit_code")) {
			break
		}
		if fileExists(filepath.Join(jobDir, "cancelled")) && !isJobAlive(jobDir, meta) {
			break
		}

		if time.Now().After(deadline) {
			log.Printf("[Agent] Log upload watcher giving up on job %s (budget exhausted); logs remain on disk for cleanup", jobID)
			return
		}

		select {
		case <-ctx.Done():
			return
		case <-time.After(scriptUploadPollInterval):
		}
	}

	u.uploadLogs(ctx, jobID, meta)
}

// RecoverPending re-arms upload watchers for script jobs whose logs were never
// uploaded (agent restart mid-job, crashed watcher, or transient upload
// failure that already exhausted its attempts is excluded via the markers).
func (u *ScriptLogUploader) RecoverPending(ctx context.Context) {
	if u.Runner == nil {
		return
	}

	baseDir := u.Runner.baseDir()
	entries, err := os.ReadDir(baseDir)
	if err != nil {
		return
	}

	for _, entry := range entries {
		if ctx.Err() != nil {
			return
		}
		if !entry.IsDir() {
			continue
		}

		jobDir := filepath.Join(baseDir, entry.Name())
		meta, err := readMeta(filepath.Join(jobDir, "meta.json"))
		if err != nil || !meta.SeparateStreams {
			continue
		}
		if fileExists(filepath.Join(jobDir, scriptUploadMarker)) ||
			fileExists(filepath.Join(jobDir, scriptUploadFailedMarker)) {
			continue
		}
		if u.resolveUploadURL(meta) == "" {
			continue
		}

		log.Printf("[Agent] Recovering remediation script log upload for job %s", meta.JobID)
		jobID := meta.JobID
		go u.WatchAndUpload(ctx, jobID)
	}
}

type gzArtifact struct {
	field  string // multipart field name: "stdout" | "stderr"
	path   string
	sha256 string
	bytes  int64
}

// uploadLogs gzips the job's full logs and POSTs them with bounded retries.
func (u *ScriptLogUploader) uploadLogs(ctx context.Context, jobID string, meta *DetachedJobMeta) {
	uploadURL := u.resolveUploadURL(meta)
	if uploadURL == "" {
		log.Printf("[Agent] No log upload endpoint for job %s; logs remain on disk", jobID)
		return
	}

	jobDir, err := u.jobDirFor(jobID)
	if err != nil {
		log.Printf("[Agent] Log upload for job %s: %v", jobID, err)
		return
	}

	stdoutSrc := filepath.Join(jobDir, "stdout.log")
	stderrSrc := filepath.Join(jobDir, "stderr.log")
	if !meta.SeparateStreams {
		stdoutSrc = filepath.Join(jobDir, "output.log")
		stderrSrc = ""
	}

	var artifacts []*gzArtifact
	cleanupGz := func() {
		for _, a := range artifacts {
			_ = os.Remove(a.path)
		}
	}

	for _, stream := range []struct{ field, src string }{
		{"stdout", stdoutSrc},
		{"stderr", stderrSrc},
	} {
		if stream.src == "" {
			continue
		}
		info, err := os.Stat(stream.src)
		if err != nil || info.Size() == 0 {
			// Missing or empty stream: skip (the backend records 'Empty').
			continue
		}
		gzPath := filepath.Join(jobDir, stream.field+".log.gz")
		sha, err := gzipFile(stream.src, gzPath)
		if err != nil {
			log.Printf("[Agent] Failed to gzip %s log for job %s: %v", stream.field, jobID, err)
			cleanupGz()
			return
		}
		artifacts = append(artifacts, &gzArtifact{
			field:  stream.field,
			path:   gzPath,
			sha256: sha,
			bytes:  info.Size(),
		})
	}

	if len(artifacts) == 0 {
		// Nothing to upload; mark converged so restart recovery skips it.
		writeUploadMarker(jobDir, scriptUploadMarker)
		return
	}

	for attempt := 1; attempt <= scriptUploadMaxAttempts; attempt++ {
		err := u.postLogs(ctx, uploadURL, jobID, artifacts)
		if err == nil {
			writeUploadMarker(jobDir, scriptUploadMarker)
			cleanupGz()
			log.Printf("[Agent] Uploaded remediation script logs for job %s", jobID)
			return
		}

		if isPermanentUploadError(err) {
			writeUploadMarker(jobDir, scriptUploadFailedMarker)
			cleanupGz()
			log.Printf("[Agent] Remediation log upload for job %s permanently rejected (%v); logs remain on disk", jobID, err)
			return
		}

		if attempt == scriptUploadMaxAttempts {
			writeUploadMarker(jobDir, scriptUploadFailedMarker)
			cleanupGz()
			log.Printf("[Agent] Remediation log upload for job %s failed after %d attempts (%v); logs remain on disk", jobID, attempt, err)
			return
		}

		backoff := scriptUploadBackoff[attempt-1]
		if attempt-1 >= len(scriptUploadBackoff) {
			backoff = scriptUploadBackoff[len(scriptUploadBackoff)-1]
		}
		select {
		case <-ctx.Done():
			cleanupGz()
			return
		case <-time.After(backoff):
		}
	}
}

// postLogs streams the gzipped artifacts as multipart form data to the backend
// archive endpoint with the agent's bearer credential.
func (u *ScriptLogUploader) postLogs(ctx context.Context, uploadURL, jobID string, artifacts []*gzArtifact) error {
	pr, pw := io.Pipe()
	mw := multipart.NewWriter(pw)

	go func() {
		var writeErr error
		for _, a := range artifacts {
			part, err := mw.CreateFormFile(a.field, filepath.Base(a.path))
			if err != nil {
				writeErr = err
				break
			}
			f, err := os.Open(a.path)
			if err != nil {
				writeErr = err
				break
			}
			_, err = io.Copy(part, f)
			_ = f.Close()
			if err != nil {
				writeErr = err
				break
			}
		}
		if writeErr == nil {
			if err := mw.WriteField("jobId", jobID); err != nil {
				writeErr = err
			}
		}
		_ = mw.Close()
		_ = pw.CloseWithError(writeErr)
	}()

	req, err := http.NewRequestWithContext(ctx, http.MethodPost, uploadURL, pr)
	if err != nil {
		_ = pw.CloseWithError(err)
		return err
	}

	req.Header.Set("Content-Type", mw.FormDataContentType())
	if u.Token != "" {
		req.Header.Set("Authorization", "Bearer "+u.Token)
	}
	if u.NodeID != "" {
		req.Header.Set("X-ControlPlane-Node-Id", u.NodeID)
	}
	for _, a := range artifacts {
		header := "X-" + strings.ToUpper(a.field[:1]) + a.field[1:] + "-Sha256"
		req.Header.Set(header, a.sha256)
	}

	resp, err := u.httpClient().Do(req)
	if err != nil {
		// Unblock the writer goroutine if it is mid-copy.
		_ = pw.CloseWithError(err)
		return err
	}
	defer resp.Body.Close()
	_, _ = io.Copy(io.Discard, io.LimitReader(resp.Body, 4096))

	if resp.StatusCode >= 200 && resp.StatusCode < 300 {
		return nil
	}
	return &uploadError{StatusCode: resp.StatusCode}
}

// gzipFile streams srcPath through gzip into dstPath (atomic temp+rename),
// returning the lowercase hex SHA-256 of the UNCOMPRESSED source bytes.
func gzipFile(srcPath, dstPath string) (string, error) {
	src, err := os.Open(srcPath)
	if err != nil {
		return "", err
	}
	defer src.Close()

	tmpPath := dstPath + ".tmp"
	dst, err := os.OpenFile(tmpPath, os.O_CREATE|os.O_WRONLY|os.O_TRUNC, 0o600)
	if err != nil {
		return "", err
	}

	// Hash the UNCOMPRESSED bytes (TeeReader on the source) so the backend can
	// verify archive integrity against the log content, not the gzip framing.
	hasher := sha256.New()
	gz := gzip.NewWriter(dst)
	if _, err := io.Copy(gz, io.TeeReader(src, hasher)); err != nil {
		_ = dst.Close()
		_ = os.Remove(tmpPath)
		return "", err
	}
	if err := gz.Close(); err != nil {
		_ = dst.Close()
		_ = os.Remove(tmpPath)
		return "", err
	}
	if err := dst.Close(); err != nil {
		_ = os.Remove(tmpPath)
		return "", err
	}
	if err := os.Rename(tmpPath, dstPath); err != nil {
		_ = os.Remove(tmpPath)
		return "", err
	}
	return hex.EncodeToString(hasher.Sum(nil)), nil
}

func writeUploadMarker(jobDir, marker string) {
	tmpPath := filepath.Join(jobDir, marker+".tmp")
	finalPath := filepath.Join(jobDir, marker)
	if err := os.WriteFile(tmpPath, []byte(time.Now().UTC().Format(time.RFC3339)), 0o600); err != nil {
		return
	}
	_ = os.Rename(tmpPath, finalPath)
}
