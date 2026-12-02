package runner

import (
	"bytes"
	"encoding/json"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"strconv"
	"strings"
	"sync"
	"time"
)

const (
	defaultMaxPollBytes = 32768
	maxPollBytesCap     = 262144
)

// DetachedJobMeta stores persistent metadata for a detached command execution.
type DetachedJobMeta struct {
	JobID     string    `json:"jobId"`
	Command   string    `json:"command"`
	Args      []string  `json:"args"`
	StartedAt time.Time `json:"startedAt"`
	PID       int       `json:"pid"`
	UnitName  string    `json:"unitName,omitempty"`
	Launcher  string    `json:"launcher"`
}

// DetachedResult represents the result of starting or polling a detached command.
type DetachedResult struct {
	Accepted       bool
	AlreadyStarted bool
	State          string // "running" | "completed" | "failed" | "not_found"
	ExitCode       *int
	NextLogOffset  int64
	Lines          []string
	Error          string
}

// DetachedRunner manages durable detached commands that survive WebSocket disconnects
// and agent service restarts.
type DetachedRunner struct {
	BaseDir string
	mu      sync.RWMutex
}

// NewDetachedRunner creates a DetachedRunner using the platform-appropriate default BaseDir.
func NewDetachedRunner() *DetachedRunner {
	return &DetachedRunner{
		BaseDir: defaultDetachedBaseDir(),
	}
}

// NewDetachedRunnerWithDir creates a DetachedRunner rooted at the given base directory.
func NewDetachedRunnerWithDir(baseDir string) *DetachedRunner {
	return &DetachedRunner{
		BaseDir: baseDir,
	}
}

func (r *DetachedRunner) baseDir() string {
	if r.BaseDir != "" {
		return r.BaseDir
	}
	return defaultDetachedBaseDir()
}

func ensureWritableDir(dir string) bool {
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return false
	}
	probe := filepath.Join(dir, fmt.Sprintf(".write-probe-%d", time.Now().UnixNano()))
	f, err := os.OpenFile(probe, os.O_CREATE|os.O_WRONLY|os.O_TRUNC, 0o600)
	if err != nil {
		return false
	}
	_ = f.Close()
	_ = os.Remove(probe)
	return true
}

func sanitizeJobID(jobID string) (string, error) {
	if strings.TrimSpace(jobID) == "" {
		return "", fmt.Errorf("jobId is required")
	}

	var b strings.Builder
	b.Grow(len(jobID))
	for i := 0; i < len(jobID); i++ {
		c := jobID[i]
		if (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-' {
			b.WriteByte(c)
		} else {
			b.WriteByte('_')
		}
	}

	sanitized := b.String()
	if sanitized == "" || strings.Trim(sanitized, "_-") == "" {
		return "", fmt.Errorf("invalid jobId %q", jobID)
	}
	return sanitized, nil
}

func resolveJobDir(baseDir, sanitizedID string) (string, error) {
	cleanBase := filepath.Clean(baseDir)
	jobDir := filepath.Clean(filepath.Join(cleanBase, sanitizedID))
	prefix := cleanBase + string(os.PathSeparator)
	if !strings.HasPrefix(jobDir, prefix) {
		return "", fmt.Errorf("resolved job directory escapes base directory")
	}
	return jobDir, nil
}

// Start launches a command detached from the agent process. If the job has already
// been started (meta.json exists), it does not spawn a duplicate process and instead
// returns the current state with AlreadyStarted=true.
func (r *DetachedRunner) Start(jobID, command string, args []string) DetachedResult {
	r.mu.Lock()
	defer r.mu.Unlock()

	sanitizedID, err := sanitizeJobID(jobID)
	if err != nil {
		return DetachedResult{
			Accepted: false,
			State:    "failed",
			Error:    err.Error(),
		}
	}

	if strings.TrimSpace(command) == "" {
		return DetachedResult{
			Accepted: false,
			State:    "failed",
			Error:    "command is required",
		}
	}

	baseDir := r.baseDir()
	jobDir, err := resolveJobDir(baseDir, sanitizedID)
	if err != nil {
		return DetachedResult{
			Accepted: false,
			State:    "failed",
			Error:    err.Error(),
		}
	}

	metaPath := filepath.Join(jobDir, "meta.json")
	if _, err := os.Stat(metaPath); err == nil {
		res := r.pollUnlocked(jobID, 0, 0)
		res.Accepted = true
		res.AlreadyStarted = true
		return res
	}

	if err := os.MkdirAll(jobDir, 0o700); err != nil {
		return DetachedResult{
			Accepted: false,
			State:    "failed",
			Error:    fmt.Sprintf("failed to create job directory: %v", err),
		}
	}

	// Pre-create output.log so concurrent polls always find it immediately.
	outLogPath := filepath.Join(jobDir, "output.log")
	if f, err := os.OpenFile(outLogPath, os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0o600); err == nil {
		_ = f.Close()
	}

	pid, unitName, launcher, err := launchDetached(jobDir, sanitizedID, command, args)
	if err != nil {
		_ = os.RemoveAll(jobDir)
		return DetachedResult{
			Accepted: false,
			State:    "failed",
			Error:    err.Error(),
		}
	}

	meta := DetachedJobMeta{
		JobID:     jobID,
		Command:   command,
		Args:      args,
		StartedAt: time.Now().UTC(),
		PID:       pid,
		UnitName:  unitName,
		Launcher:  launcher,
	}

	if err := writeMetaAtomic(metaPath, &meta); err != nil {
		return DetachedResult{
			Accepted: false,
			State:    "failed",
			Error:    fmt.Sprintf("failed to write meta.json: %v", err),
		}
	}

	return DetachedResult{
		Accepted:       true,
		AlreadyStarted: false,
		State:          "running",
		NextLogOffset:  0,
	}
}

// Poll inspects a detached job's execution state and reads new log lines starting from logOffset.
func (r *DetachedRunner) Poll(jobID string, logOffset int64, maxBytes int) DetachedResult {
	r.mu.RLock()
	defer r.mu.RUnlock()
	return r.pollUnlocked(jobID, logOffset, maxBytes)
}

func (r *DetachedRunner) pollUnlocked(jobID string, logOffset int64, maxBytes int) DetachedResult {
	if logOffset < 0 {
		logOffset = 0
	}
	if maxBytes <= 0 {
		maxBytes = defaultMaxPollBytes
	}
	if maxBytes > maxPollBytesCap {
		maxBytes = maxPollBytesCap
	}

	sanitizedID, err := sanitizeJobID(jobID)
	if err != nil {
		return DetachedResult{
			Accepted:      false,
			State:         "not_found",
			NextLogOffset: logOffset,
			Error:         err.Error(),
		}
	}

	jobDir, err := resolveJobDir(r.baseDir(), sanitizedID)
	if err != nil {
		return DetachedResult{
			Accepted:      false,
			State:         "not_found",
			NextLogOffset: logOffset,
			Error:         err.Error(),
		}
	}

	metaPath := filepath.Join(jobDir, "meta.json")
	meta, err := readMeta(metaPath)
	if err != nil {
		if os.IsNotExist(err) {
			return DetachedResult{
				Accepted:      false,
				State:         "not_found",
				NextLogOffset: logOffset,
			}
		}
		return DetachedResult{
			Accepted:      false,
			State:         "failed",
			NextLogOffset: logOffset,
			Error:         fmt.Sprintf("failed to read meta.json: %v", err),
		}
	}

	exitCodePath := filepath.Join(jobDir, "exit_code")
	var (
		state    string
		exitCode *int
		errMsg   string
		finished bool
	)

	if ec, ok := readExitCode(exitCodePath); ok {
		exitCode = &ec
		finished = true
		if ec == 0 {
			state = "completed"
		} else {
			state = "failed"
		}
	} else if isJobAlive(jobDir, meta) {
		state = "running"
		finished = false
	} else {
		// Re-read exit_code once to handle the race where the process wrote exit_code
		// and terminated between our first read and the liveness check.
		if ec, ok := readExitCode(exitCodePath); ok {
			exitCode = &ec
			finished = true
			if ec == 0 {
				state = "completed"
			} else {
				state = "failed"
			}
		} else {
			finished = true
			state = "failed"
			errMsg = "Detached process exited unexpectedly without writing exit_code"
		}
	}

	lines, nextOffset := readLogLines(filepath.Join(jobDir, "output.log"), logOffset, maxBytes, finished)

	return DetachedResult{
		Accepted:      true,
		State:         state,
		ExitCode:      exitCode,
		NextLogOffset: nextOffset,
		Lines:         lines,
		Error:         errMsg,
	}
}

// CleanupOldJobs removes finished or dead detached job directories older than maxAge.
func (r *DetachedRunner) CleanupOldJobs(maxAge time.Duration) error {
	r.mu.Lock()
	defer r.mu.Unlock()

	baseDir := r.baseDir()
	entries, err := os.ReadDir(baseDir)
	if err != nil {
		if os.IsNotExist(err) {
			return nil
		}
		return err
	}

	now := time.Now()
	for _, entry := range entries {
		if !entry.IsDir() {
			continue
		}
		jobDir := filepath.Join(baseDir, entry.Name())

		exitCodePath := filepath.Join(jobDir, "exit_code")
		if info, err := os.Stat(exitCodePath); err == nil {
			if now.Sub(info.ModTime()) > maxAge {
				_ = os.RemoveAll(jobDir)
			}
			continue
		}

		metaPath := filepath.Join(jobDir, "meta.json")
		if info, err := os.Stat(metaPath); err == nil {
			if now.Sub(info.ModTime()) > maxAge {
				meta, readErr := readMeta(metaPath)
				if readErr != nil || !isJobAlive(jobDir, meta) {
					_ = os.RemoveAll(jobDir)
				}
			}
			continue
		}

		// Directory without exit_code or meta.json: clean up if stale.
		if info, err := entry.Info(); err == nil && now.Sub(info.ModTime()) > maxAge {
			_ = os.RemoveAll(jobDir)
		}
	}

	return nil
}

func writeMetaAtomic(metaPath string, meta *DetachedJobMeta) error {
	data, err := json.MarshalIndent(meta, "", "  ")
	if err != nil {
		return err
	}
	tmpPath := metaPath + ".tmp"
	if err := os.WriteFile(tmpPath, data, 0o600); err != nil {
		return err
	}
	return os.Rename(tmpPath, metaPath)
}

func readMeta(metaPath string) (*DetachedJobMeta, error) {
	data, err := os.ReadFile(metaPath)
	if err != nil {
		return nil, err
	}
	var meta DetachedJobMeta
	if err := json.Unmarshal(data, &meta); err != nil {
		return nil, err
	}
	return &meta, nil
}

func readExitCode(exitCodePath string) (int, bool) {
	data, err := os.ReadFile(exitCodePath)
	if err != nil {
		return 0, false
	}
	trimmed := strings.TrimSpace(string(data))
	if trimmed == "" {
		return 0, false
	}
	ec, err := strconv.Atoi(trimmed)
	if err != nil {
		return 0, false
	}
	return ec, true
}

func readPIDFile(pidPath string) int {
	data, err := os.ReadFile(pidPath)
	if err != nil {
		return 0
	}
	pid, err := strconv.Atoi(strings.TrimSpace(string(data)))
	if err != nil || pid <= 0 {
		return 0
	}
	return pid
}

func isJobAlive(jobDir string, meta *DetachedJobMeta) bool {
	if meta == nil {
		return false
	}
	if meta.UnitName != "" && isSystemdUnitActive(meta.UnitName) {
		return true
	}
	if pid := readPIDFile(filepath.Join(jobDir, "pid")); pid > 0 && isProcessAlive(pid) {
		return true
	}
	if meta.PID > 0 && isProcessAlive(meta.PID) {
		return true
	}
	return false
}

func readLogLines(logPath string, logOffset int64, maxBytes int, finished bool) ([]string, int64) {
	f, err := os.Open(logPath)
	if err != nil {
		return nil, logOffset
	}
	defer f.Close()

	info, err := f.Stat()
	if err != nil {
		return nil, logOffset
	}
	fileSize := info.Size()
	if logOffset >= fileSize {
		return nil, logOffset
	}

	if _, err := f.Seek(logOffset, io.SeekStart); err != nil {
		return nil, logOffset
	}

	buf := make([]byte, maxBytes)
	n, readErr := io.ReadFull(f, buf)
	if n == 0 {
		return nil, logOffset
	}

	chunk := buf[:n]
	atEOF := readErr == io.EOF || readErr == io.ErrUnexpectedEOF || (logOffset+int64(n) >= fileSize)

	if finished && atEOF {
		nextOffset := logOffset + int64(len(chunk))
		data := chunk
		if len(data) > 0 && data[len(data)-1] == '\n' {
			data = data[:len(data)-1]
		}
		return splitLines(data), nextOffset
	}

	lastNL := bytes.LastIndexByte(chunk, '\n')
	if lastNL >= 0 {
		nextOffset := logOffset + int64(lastNL+1)
		return splitLines(chunk[:lastNL]), nextOffset
	}

	// No newline found in chunk: if chunk hit maxBytes, emit it so a single ultra-long line
	// without newlines cannot stall log polling indefinitely.
	if len(chunk) >= maxBytes {
		return []string{strings.TrimRight(string(chunk), "\r")}, logOffset + int64(len(chunk))
	}

	return nil, logOffset
}

func splitLines(data []byte) []string {
	raw := strings.Split(string(data), "\n")
	lines := make([]string, len(raw))
	for i, line := range raw {
		lines[i] = strings.TrimRight(line, "\r")
	}
	return lines
}
