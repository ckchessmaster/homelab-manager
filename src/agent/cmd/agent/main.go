package main

import (
	"context"
	cryptorand "crypto/rand"
	"crypto/tls"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"log"
	"math/rand"
	"net/http"
	"net/url"
	"os"
	"os/signal"
	"strings"
	"sync"
	"syscall"
	"time"

	"controlplane-agent/internal/config"
	"controlplane-agent/internal/enroll"
	"controlplane-agent/internal/hardware"
	"controlplane-agent/internal/licensing"
	"controlplane-agent/internal/lifecycle"
	"controlplane-agent/internal/metrics"
	"controlplane-agent/internal/packages"
	"controlplane-agent/internal/runner"
	"controlplane-agent/internal/sbom"
	"controlplane-agent/internal/service"

	"github.com/gorilla/websocket"
)

var (
	Version = "1.13.1"
)

type HeartbeatPayload struct {
	Type           string                           `json:"type"`
	NodeID         string                           `json:"nodeId"`
	Hostname       string                           `json:"hostname"`
	AgentVersion   string                           `json:"agentVersion"`
	KernelVersion  string                           `json:"kernelVersion"`
	BootID         string                           `json:"bootId,omitempty"`
	SessionID      string                           `json:"sessionId,omitempty"`
	Capabilities   []string                         `json:"capabilities,omitempty"`
	PendingReboot  bool                             `json:"pendingReboot"`
	PackageManager string                           `json:"packageManager"`
	Metrics        *metrics.Metrics                 `json:"metrics"`
	PackageSummary *packages.PackageSummary         `json:"packageSummary"`
	Hardware       *hardware.HardwareSummary        `json:"hardware,omitempty"`
	WindowsLicense *licensing.WindowsLicenseSummary `json:"windowsLicense,omitempty"`
}

type CommandEnvelope struct {
	Type      string   `json:"type"`
	JobID     string   `json:"jobId"`
	RequestID string   `json:"requestId,omitempty"`
	Command   string   `json:"command"`
	Args      []string `json:"args"`
	LogOffset int64    `json:"logOffset,omitempty"`
	MaxBytes  int      `json:"maxBytes,omitempty"`
	// Shell selects the execution shell. Remediation script runs use
	// 'powershell'/'pwsh' (windows) or 'bash'/'sh' (linux) — the detached
	// runner validates them against runtime.GOOS and fails closed on mismatch.
	// The enrollment EXECUTE_COMMAND flow additionally accepts "auto" | "cmd" |
	// "direct"; when omitted or empty, legacy direct execution is preserved.
	Shell string `json:"shell,omitempty"`

	// --- Remediation script execution (START_DETACHED_COMMAND with script) ---

	// ScriptContent + ScriptSha256: the normalized script body and its
	// lowercase hex SHA-256 (re-verified by the agent before launch; any
	// mismatch fails closed). OsType/Shell are validated against runtime.GOOS
	// (no silent cross-shell fallback).
	ScriptContent  string `json:"scriptContent,omitempty"`
	ScriptSha256   string `json:"scriptSha256,omitempty"`
	OsType         string `json:"osType,omitempty"`
	TimeoutSeconds int    `json:"timeoutSeconds,omitempty"`
	// SeparateStreams writes stdout.log + stderr.log independently (legacy
	// update jobs keep the merged output.log).
	SeparateStreams     bool `json:"separateStreams,omitempty"`
	CleanupScriptOnExit bool `json:"cleanupScriptOnExit,omitempty"`
	// LogUploadUrl overrides the derived log archive endpoint; HostId/RunHostId
	// feed the deterministic derivation when it is absent.
	LogUploadUrl string `json:"logUploadUrl,omitempty"`
	HostId       string `json:"hostId,omitempty"`
	RunHostId    string `json:"runHostId,omitempty"`
	// StdoutOffset/StderrOffset are the per-stream poll cursors for
	// POLL_DETACHED_COMMAND on separate-stream jobs.
	StdoutOffset int64 `json:"stdoutOffset,omitempty"`
	StderrOffset int64 `json:"stderrOffset,omitempty"`
}

type EnrollTokenEnvelope struct {
	Type      string `json:"type"`
	RequestID string `json:"requestId"`
	Token     string `json:"token"`
	HubURL    string `json:"hubUrl,omitempty"`
	NodeID    string `json:"nodeId,omitempty"`
}

type EnrollTokenAckMessage struct {
	Type      string `json:"type"`
	RequestID string `json:"requestId"`
	Status    string `json:"status"`
	Error     string `json:"error,omitempty"`
}

type DetachedCommandResponse struct {
	Type           string   `json:"type"`
	NodeID         string   `json:"nodeId"`
	RequestID      string   `json:"requestId"`
	JobID          string   `json:"jobId"`
	Accepted       bool     `json:"accepted"`
	AlreadyStarted bool     `json:"alreadyStarted"`
	State          string   `json:"state"`
	ExitCode       *int     `json:"exitCode,omitempty"`
	NextLogOffset  int64    `json:"nextLogOffset"`
	Lines          []string `json:"lines,omitempty"`
	Error          string   `json:"error,omitempty"`

	// --- Separate stdout/stderr streams (remediation script jobs) ---

	StdoutLines      []string `json:"stdoutLines,omitempty"`
	StderrLines      []string `json:"stderrLines,omitempty"`
	NextStdoutOffset int64    `json:"nextStdoutOffset"`
	NextStderrOffset int64    `json:"nextStderrOffset"`
	StdoutBytes      int64    `json:"stdoutBytes"`
	StderrBytes      int64    `json:"stderrBytes"`
	Canceled         bool     `json:"canceled,omitempty"`
	TimedOut         bool     `json:"timedOut,omitempty"`
}

type UpdateEnvelope struct {
	Type          string   `json:"type"`
	JobID         string   `json:"jobId"`
	DownloadURL   string   `json:"downloadUrl"`
	TargetVersion string   `json:"targetVersion"`
	Command       string   `json:"command"`
	Args          []string `json:"args"`
}

type FrameEnvelope struct {
	Type   string       `json:"type"`
	NodeID string       `json:"nodeId"`
	Frame  runner.Frame `json:"frame"`
}

type PackageCache struct {
	mu      sync.RWMutex
	summary *packages.PackageSummary
}

func (pc *PackageCache) Get() *packages.PackageSummary {
	pc.mu.RLock()
	defer pc.mu.RUnlock()
	return pc.summary
}

func (pc *PackageCache) Set(s *packages.PackageSummary) {
	pc.mu.Lock()
	defer pc.mu.Unlock()
	pc.summary = s
}

// activeSessionWriter routes long-lived background job frames (e.g.,
// collect_sbom) through whichever WebSocket session is currently connected so
// an API pod restart/OOMKill mid-scan never strands completion frames on a dead
// socket. Pending terminal system frames are buffered while disconnected (capped)
// and flushed automatically when the next session binds.
type activeSessionWriter struct {
	mu      sync.Mutex
	session string
	fn      func(interface{}) error
	pending []interface{}
}

const maxPendingTerminalFrames = 32

func newActiveSessionWriter() *activeSessionWriter {
	return &activeSessionWriter{}
}

// Set binds the active WebSocket writer for sessionID and flushes any buffered
// terminal frames captured while disconnected.
func (w *activeSessionWriter) Set(sessionID string, fn func(interface{}) error) {
	w.mu.Lock()
	w.session = sessionID
	w.fn = fn
	pending := w.pending
	w.pending = nil
	w.mu.Unlock()

	if fn == nil || len(pending) == 0 {
		return
	}
	var retry []interface{}
	for _, msg := range pending {
		if err := fn(msg); err != nil {
			retry = append(retry, msg)
		}
	}
	if len(retry) > 0 {
		w.mu.Lock()
		// Prepend unsent frames (respecting cap) so ordering stays intact.
		combined := append(retry, w.pending...)
		if len(combined) > maxPendingTerminalFrames {
			combined = combined[len(combined)-maxPendingTerminalFrames:]
		}
		w.pending = combined
		w.mu.Unlock()
	}
}

// Clear detaches the writer only if it still belongs to sessionID, preventing a
// closing old session from clearing a newer reconnected session.
func (w *activeSessionWriter) Clear(sessionID string) {
	w.mu.Lock()
	defer w.mu.Unlock()
	if w.session == sessionID {
		w.session = ""
		w.fn = nil
	}
}

// WriteJSON sends v on the active session writer. When persistOnFailure is true
// (terminal system frames), a disconnected or failing write buffers v for flush
// on the next reconnect.
func (w *activeSessionWriter) WriteJSON(v interface{}, persistOnFailure bool) error {
	w.mu.Lock()
	fn := w.fn
	w.mu.Unlock()

	if fn == nil {
		if persistOnFailure {
			w.bufferPending(v)
		}
		return errors.New("no active agent session")
	}

	err := fn(v)
	if err != nil && persistOnFailure {
		w.bufferPending(v)
	}
	return err
}

func (w *activeSessionWriter) bufferPending(v interface{}) {
	w.mu.Lock()
	defer w.mu.Unlock()
	if len(w.pending) >= maxPendingTerminalFrames {
		copy(w.pending, w.pending[1:])
		w.pending[len(w.pending)-1] = v
		return
	}
	w.pending = append(w.pending, v)
}

// sbomCancelRegistry tracks in-flight collect_sbom runs so the backend can
// cancel them (CANCEL_COMMAND). Cancellation kills the syft subprocess (via the
// linked context), deletes the phase-1 temp file, and aborts upload retries.
type sbomCancelRegistry struct {
	mu   sync.Mutex
	jobs map[string]context.CancelFunc
}

func newSBOMCancelRegistry() *sbomCancelRegistry {
	return &sbomCancelRegistry{jobs: map[string]context.CancelFunc{}}
}

func (r *sbomCancelRegistry) register(jobID string, cancel context.CancelFunc) {
	r.mu.Lock()
	defer r.mu.Unlock()
	r.jobs[jobID] = cancel
}

func (r *sbomCancelRegistry) unregister(jobID string) {
	r.mu.Lock()
	defer r.mu.Unlock()
	delete(r.jobs, jobID)
}

// cancel cancels SBOM collections and returns how many were canceled.
//   - A concrete non-empty, non-zero-GUID jobID cancels exactly that run.
//   - An empty or zero-GUID jobID with command "collect_sbom" cancels ALL active
//     SBOM runs: the receiving API pod may not know the originating pod's random
//     jobId (cross-replica cancel via the message bus), so Guid.Empty is the
//     fleet-wide wildcard. Any other command with a wildcard jobID is ignored.
func (r *sbomCancelRegistry) cancel(jobID, command string) int {
	r.mu.Lock()
	defer r.mu.Unlock()

	normalized := strings.ToLower(strings.TrimSpace(jobID))
	if normalized != "" && normalized != "00000000-0000-0000-0000-000000000000" {
		if cancel, ok := r.jobs[jobID]; ok {
			cancel()
			return 1
		}
		return 0
	}

	if command != "collect_sbom" {
		return 0
	}

	canceled := 0
	for _, cancel := range r.jobs {
		cancel()
		canceled++
	}
	return canceled
}

type HardwareCache struct {
	mu      sync.RWMutex
	summary *hardware.HardwareSummary
}

func (hc *HardwareCache) Get() *hardware.HardwareSummary {
	hc.mu.RLock()
	defer hc.mu.RUnlock()
	return hc.summary
}

func (hc *HardwareCache) Set(s *hardware.HardwareSummary) {
	hc.mu.Lock()
	defer hc.mu.Unlock()
	hc.summary = s
}

type LicenseCache struct {
	mu      sync.RWMutex
	summary *licensing.WindowsLicenseSummary
}

func (lc *LicenseCache) Get() *licensing.WindowsLicenseSummary {
	lc.mu.RLock()
	defer lc.mu.RUnlock()
	return lc.summary
}

func (lc *LicenseCache) Set(s *licensing.WindowsLicenseSummary) {
	lc.mu.Lock()
	defer lc.mu.Unlock()
	lc.summary = s
}

const (
	writeWait  = 5 * time.Second
	pongWait   = 35 * time.Second
	pingPeriod = 15 * time.Second
)

func main() {
	cfg, err := config.LoadConfig(Version)
	if err != nil {
		log.Fatalf("Configuration error: %v", err)
	}

	if cfg.ShowVersion {
		fmt.Println(Version)
		return
	}

	collector := metrics.NewCollector()
	pkgInspector := packages.DetectInspector()
	hwInspector := hardware.DetectInspector()
	licenseInspector := licensing.DetectInspector()
	procRunner := runner.NewProcessRunner()
	detachedRunner := runner.NewDetachedRunner()

	// Test mode: output vitals to stdout and exit
	if cfg.TestMetrics {
		runTestMetrics(collector, pkgInspector, hwInspector)
		return
	}

	if err := detachedRunner.CleanupOldJobs(24 * time.Hour); err != nil {
		log.Printf("[Agent] Initial detached job cleanup warning: %v", err)
	}

	if service.IsWindowsService() {
		log.Printf("[Agent %s] Running as Windows Service", Version)
		err := service.RunAsService("ControlPlaneAgent", func(ctx context.Context) error {
			return runAgentLoop(ctx, cfg, collector, pkgInspector, hwInspector, licenseInspector, procRunner, detachedRunner)
		})
		if err != nil {
			log.Fatalf("Windows service error: %v", err)
		}
		return
	}

	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()

	sigChan := make(chan os.Signal, 1)
	signal.Notify(sigChan, os.Interrupt, syscall.SIGTERM)

	go func() {
		sig := <-sigChan
		log.Printf("[Agent] Received shutdown signal %s, initiating graceful shutdown...", sig)
		cancel()
	}()

	if err := runAgentLoop(ctx, cfg, collector, pkgInspector, hwInspector, licenseInspector, procRunner, detachedRunner); err != nil {
		log.Printf("[Agent] Agent loop terminated: %v", err)
	}
}

func runAgentLoop(
	ctx context.Context,
	cfg *config.Config,
	collector metrics.Collector,
	pkgInspector packages.Inspector,
	hwInspector hardware.Inspector,
	licenseInspector licensing.Inspector,
	procRunner *runner.ProcessRunner,
	detachedRunner *runner.DetachedRunner,
) error {
	hostname, _ := os.Hostname()
	log.Printf("[Agent %s] Starting ControlPlane agent for node '%s' (ID: %s)", Version, hostname, cfg.NodeID)

	pkgCache := &PackageCache{}
	hwCache := &HardwareCache{}
	licenseCache := &LicenseCache{}
	sbomCancels := newSBOMCancelRegistry()
	sessionWriter := newActiveSessionWriter()

	// Remediation script log uploader: gzips + POSTs full stdout/stderr logs of
	// finished script jobs to the backend archive endpoint. RecoverPending
	// re-arms watchers for script jobs whose logs were never uploaded (e.g.
	// the agent restarted mid-job).
	scriptUploader := runner.NewScriptLogUploader(
		detachedRunner,
		resolveAPIBaseURL(cfg),
		cfg.NodeID,
		cfg.Token,
		cfg.Insecure,
	)
	go scriptUploader.RecoverPending(ctx)

	// Initial package inspection in background immediately
	go func() {
		inspectCtx, inspectCancel := context.WithTimeout(context.Background(), 30*time.Second)
		defer inspectCancel()
		if s, err := pkgInspector.Inspect(inspectCtx); err == nil {
			pkgCache.Set(s)
		}
	}()

	// Initial hardware inspection in background immediately
	go func() {
		inspectCtx, inspectCancel := context.WithTimeout(context.Background(), 45*time.Second)
		defer inspectCancel()
		if s, err := hwInspector.Inspect(inspectCtx); err == nil {
			hwCache.Set(s)
		}
	}()

	// Initial license inspection in background immediately
	go func() {
		inspectCtx, inspectCancel := context.WithTimeout(context.Background(), 30*time.Second)
		defer inspectCancel()
		if s, err := licenseInspector.Inspect(inspectCtx); err == nil && s != nil {
			licenseCache.Set(s)
		}
	}()

	// Periodic package inspection every 10 minutes
	go func() {
		pkgTicker := time.NewTicker(10 * time.Minute)
		defer pkgTicker.Stop()
		for {
			select {
			case <-ctx.Done():
				return
			case <-pkgTicker.C:
				inspectCtx, inspectCancel := context.WithTimeout(context.Background(), 60*time.Second)
				if s, err := pkgInspector.Inspect(inspectCtx); err == nil {
					pkgCache.Set(s)
				}
				inspectCancel()
			}
		}
	}()

	// Periodic hardware inspection every 10 minutes
	go func() {
		hwTicker := time.NewTicker(10 * time.Minute)
		defer hwTicker.Stop()
		for {
			select {
			case <-ctx.Done():
				return
			case <-hwTicker.C:
				inspectCtx, inspectCancel := context.WithTimeout(context.Background(), 45*time.Second)
				if s, err := hwInspector.Inspect(inspectCtx); err == nil {
					hwCache.Set(s)
				}
				inspectCancel()
			}
		}
	}()

	// Periodic license inspection every 60 minutes
	go func() {
		licTicker := time.NewTicker(60 * time.Minute)
		defer licTicker.Stop()
		for {
			select {
			case <-ctx.Done():
				return
			case <-licTicker.C:
				inspectCtx, inspectCancel := context.WithTimeout(context.Background(), 45*time.Second)
				if s, err := licenseInspector.Inspect(inspectCtx); err == nil && s != nil {
					licenseCache.Set(s)
				}
				inspectCancel()
			}
		}
	}()

	// Tier 1 fast OS inventory: collected at startup and every
	// cfg.InventoryInterval (default 6h, --inventory-interval). Best-effort:
	// failures are logged, never fatal to the agent loop.
	go func() {
		collectInventory(ctx, cfg)
		invTicker := time.NewTicker(cfg.InventoryInterval)
		defer invTicker.Stop()
		for {
			select {
			case <-ctx.Done():
				return
			case <-invTicker.C:
				collectInventory(ctx, cfg)
			}
		}
	}()

	// Periodic detached job cleanup every 6 hours
	go func() {
		cleanupTicker := time.NewTicker(6 * time.Hour)
		defer cleanupTicker.Stop()
		for {
			select {
			case <-ctx.Done():
				return
			case <-cleanupTicker.C:
				if err := detachedRunner.CleanupOldJobs(24 * time.Hour); err != nil {
					log.Printf("[Agent] Periodic detached job cleanup warning: %v", err)
				}
			}
		}
	}()

	// Outbound persistent connection loop
	backoff := 1 * time.Second
	maxBackoff := 15 * time.Second
	hubURLs := cfg.GetHubURLs()
	currentHubIdx := 0
	consecutiveFailures := 0

	for {
		select {
		case <-ctx.Done():
			log.Println("[Agent] Exiting cleanly.")
			return nil
		default:
		}

		targetHubURL := cfg.HubURL
		if len(hubURLs) > 0 {
			targetHubURL = hubURLs[currentHubIdx]
		}

		sessionStart := time.Now()
		err := runAgentSession(ctx, targetHubURL, cfg, hostname, collector, pkgCache, hwCache, licenseCache, hwInspector, licenseInspector, procRunner, detachedRunner, sbomCancels, sessionWriter, scriptUploader, func() {
			// Successfully connected & registered
			backoff = 1 * time.Second
			consecutiveFailures = 0
		})

		if ctx.Err() != nil {
			log.Println("[Agent] Exiting cleanly.")
			return nil
		}

		// If session was connected for more than 10 seconds, reset backoff for fast recovery
		if time.Since(sessionStart) > 10*time.Second {
			backoff = 1 * time.Second
			consecutiveFailures = 0
		}

		if err != nil {
			consecutiveFailures++
			if len(hubURLs) > 1 && consecutiveFailures >= 2 {
				currentHubIdx = (currentHubIdx + 1) % len(hubURLs)
				log.Printf("[Agent] Primary hub connection failed; failing over to secondary hub: %s", hubURLs[currentHubIdx])
				consecutiveFailures = 0
			}

			// Add slight jitter (0-500ms) to prevent thundering herd
			jitter := time.Duration(rand.Intn(500)) * time.Millisecond
			sleepDuration := backoff + jitter
			log.Printf("[Agent] Session ended with error: %v. Reconnecting in %v...", err, sleepDuration.Round(time.Millisecond))

			select {
			case <-time.After(sleepDuration):
			case <-ctx.Done():
				return nil
			}

			backoff *= 2
			if backoff > maxBackoff {
				backoff = maxBackoff
			}
		}
	}
}

func runAgentSession(
	ctx context.Context,
	targetHubURL string,
	cfg *config.Config,
	hostname string,
	collector metrics.Collector,
	pkgCache *PackageCache,
	hwCache *HardwareCache,
	licenseCache *LicenseCache,
	hwInspector hardware.Inspector,
	licenseInspector licensing.Inspector,
	procRunner *runner.ProcessRunner,
	detachedRunner *runner.DetachedRunner,
	sbomCancels *sbomCancelRegistry,
	sessionWriter *activeSessionWriter,
	scriptUploader *runner.ScriptLogUploader,
	onConnected func(),
) error {
	sessionID := generateSessionID()
	u, err := url.Parse(targetHubURL)
	if err != nil {
		return fmt.Errorf("invalid hub url '%s': %w", targetHubURL, err)
	}

	headers := make(http.Header)
	if cfg.Token != "" {
		headers.Set("Authorization", "Bearer "+cfg.Token)
		headers.Set("X-ControlPlane-Node-Id", cfg.NodeID)
	}
	headers.Set("X-ControlPlane-Hostname", hostname)

	log.Printf("[Agent] Dialing hub at %s...", u.String())
	dialer := &websocket.Dialer{
		Proxy:            http.ProxyFromEnvironment,
		HandshakeTimeout: 45 * time.Second,
	}
	if cfg.Insecure {
		dialer.TLSClientConfig = &tls.Config{
			InsecureSkipVerify: true,
		}
	}
	conn, resp, err := dialer.DialContext(ctx, u.String(), headers)
	if err != nil {
		if resp != nil {
			return fmt.Errorf("handshake failed with status %d: %w", resp.StatusCode, err)
		}
		return fmt.Errorf("dial failed: %w", err)
	}
	defer conn.Close()

	log.Printf("[Agent] Connected to hub. Node registration verified.")
	if onConnected != nil {
		onConnected()
	}

	var writeMu sync.Mutex
	writeJSON := func(v interface{}) error {
		writeMu.Lock()
		defer writeMu.Unlock()
		conn.SetWriteDeadline(time.Now().Add(writeWait))
		return conn.WriteJSON(v)
	}

	// Bind the reconnect-safe writer for long-lived collect_sbom frames so a
	// disconnect/reconnect does not silently discard terminal frames.
	if sessionWriter != nil {
		sessionWriter.Set(sessionID, writeJSON)
		defer sessionWriter.Clear(sessionID)
	}

	// Set initial read deadline
	conn.SetReadDeadline(time.Now().Add(pongWait))

	// Keepalive: handle incoming ping frames from server by responding with pong and extending deadline
	conn.SetPingHandler(func(appData string) error {
		conn.SetReadDeadline(time.Now().Add(pongWait))
		writeMu.Lock()
		defer writeMu.Unlock()
		return conn.WriteControl(websocket.PongMessage, []byte(appData), time.Now().Add(writeWait))
	})

	// Keepalive: handle incoming pong frames from server by extending deadline
	conn.SetPongHandler(func(string) error {
		conn.SetReadDeadline(time.Now().Add(pongWait))
		return nil
	})

	// Send initial heartbeat immediately upon connection
	sendHeartbeat(cfg, hostname, sessionID, collector, pkgCache, hwCache, licenseCache, writeJSON)

	// Periodic heartbeat timer
	ticker := time.NewTicker(cfg.HeartbeatInterval)
	defer ticker.Stop()

	// Periodic client ping ticker
	pingTicker := time.NewTicker(pingPeriod)
	defer pingTicker.Stop()

	errChan := make(chan error, 3)

	// Heartbeat sender loop
	go func() {
		for {
			select {
			case <-ctx.Done():
				return
			case <-ticker.C:
				if err := sendHeartbeat(cfg, hostname, sessionID, collector, pkgCache, hwCache, licenseCache, writeJSON); err != nil {
					log.Printf("[Agent] Heartbeat transmission failed: %v", err)
					errChan <- err
					return
				}
			}
		}
	}()

	// Outgoing ping sender loop (keeps NAT tables active and triggers pong)
	go func() {
		for {
			select {
			case <-ctx.Done():
				return
			case <-pingTicker.C:
				writeMu.Lock()
				err := conn.WriteControl(websocket.PingMessage, []byte{}, time.Now().Add(writeWait))
				writeMu.Unlock()
				if err != nil {
					log.Printf("[Agent] Ping transmission failed: %v", err)
					errChan <- err
					return
				}
			}
		}
	}()

	// Incoming message reader loop
	go func() {
		for {
			_, message, err := conn.ReadMessage()
			if err != nil {
				errChan <- err
				return
			}
			conn.SetReadDeadline(time.Now().Add(pongWait))

			var base struct {
				Type string `json:"type"`
			}
			if err := json.Unmarshal(message, &base); err != nil {
				continue
			}

			if base.Type == "CMD_REBOOT" {
				var cmd CommandEnvelope
				if err := json.Unmarshal(message, &cmd); err == nil {
					go func(envelope CommandEnvelope) {
						log.Printf("[Agent] Handling CMD_REBOOT for Job %s", envelope.JobID)
						_ = lifecycle.TriggerReboot(ctx, envelope.JobID, cfg.NodeID, writeJSON)
					}(cmd)
				}
			} else if base.Type == "CMD_SELF_UPDATE" {
				var updateEnv UpdateEnvelope
				if err := json.Unmarshal(message, &updateEnv); err == nil {
					if updateEnv.DownloadURL == "" && updateEnv.Command != "" {
						updateEnv.DownloadURL = updateEnv.Command
					}
					if updateEnv.TargetVersion == "" && len(updateEnv.Args) > 0 {
						updateEnv.TargetVersion = updateEnv.Args[0]
					}
					go func(envelope UpdateEnvelope) {
						log.Printf("[Agent] Handling CMD_SELF_UPDATE for Job %s (Target: %s)", envelope.JobID, envelope.TargetVersion)
						_ = lifecycle.PerformSelfUpdate(ctx, envelope.JobID, cfg.NodeID, envelope.DownloadURL, envelope.TargetVersion, Version, cfg.Token, cfg.Insecure, writeJSON)
					}(updateEnv)
				}
			} else if base.Type == "CMD_HARDWARE_SCAN" {
				go func() {
					log.Printf("[Agent] Handling on-demand CMD_HARDWARE_SCAN...")
					inspectCtx, cancel := context.WithTimeout(context.Background(), 45*time.Second)
					defer cancel()
					if s, err := hwInspector.Inspect(inspectCtx); err == nil {
						hwCache.Set(s)
						_ = sendHeartbeat(cfg, hostname, sessionID, collector, pkgCache, hwCache, licenseCache, writeJSON)
					}
				}()
			} else if base.Type == "CMD_LICENSE_SCAN" {
				go func() {
					log.Printf("[Agent] Handling on-demand CMD_LICENSE_SCAN...")
					inspectCtx, cancel := context.WithTimeout(context.Background(), 45*time.Second)
					defer cancel()
					if s, err := licenseInspector.Inspect(inspectCtx); err == nil && s != nil {
						licenseCache.Set(s)
						_ = sendHeartbeat(cfg, hostname, sessionID, collector, pkgCache, hwCache, licenseCache, writeJSON)
					}
				}()
			} else if base.Type == "EXECUTE_COMMAND" {
				var cmd CommandEnvelope
				if err := json.Unmarshal(message, &cmd); err == nil {
					if cmd.Command == "collect_sbom" {
						// Register the cancel function BEFORE spawning so a
						// CANCEL_COMMAND arriving immediately after dispatch still
						// finds this run.
						sbomCtx, sbomCancel := context.WithCancel(ctx)
						sbomCancels.register(cmd.JobID, sbomCancel)
						go func(envelope CommandEnvelope, runCtx context.Context, cancel context.CancelFunc) {
							defer cancel()
							defer sbomCancels.unregister(envelope.JobID)
							log.Printf("[Agent] Handling collect_sbom for Job %s", envelope.JobID)
							sbomWrite := newSessionFrameWriter(sessionWriter, writeJSON)
							runSBOMCollection(runCtx, cfg, envelope.JobID, envelope.Args, sbomWrite)
						}(cmd, sbomCtx, sbomCancel)
					} else if cmd.Command == "collect_inventory" {
						go func(envelope CommandEnvelope) {
							log.Printf("[Agent] Handling collect_inventory for Job %s", envelope.JobID)
							invCtx, invCancel := context.WithTimeout(ctx, inventoryCollectionTimeout)
							defer invCancel()
							runInventoryCollection(invCtx, cfg, envelope.JobID, newSessionFrameWriter(sessionWriter, writeJSON))
						}(cmd)
					} else {
						go func(envelope CommandEnvelope) {
							// Route through ExecuteCommandWithShell so the backend-selected
							// shell (powershell/cmd/sh/bash) takes effect on the wire (review #7).
							// The runner redacts cpat_ tokens from all log output and frames.
							log.Printf("[Agent] Executing command for Job %s (shell=%q): %s", envelope.JobID, envelope.Shell, runner.RedactSensitiveData(fmt.Sprintf("%s %s", envelope.Command, strings.Join(envelope.Args, " "))))
							_ = procRunner.ExecuteCommandWithShell(ctx, envelope.JobID, envelope.Shell, envelope.Command, envelope.Args, func(f runner.Frame) {
								_ = writeJSON(FrameEnvelope{
									Type:   "FRAME",
									NodeID: cfg.NodeID,
									Frame:  f,
								})
							})
						}(cmd)
					}
				}
			} else if base.Type == "CANCEL_COMMAND" {
				var cmd CommandEnvelope
				if err := json.Unmarshal(message, &cmd); err == nil {
					canceled := sbomCancels.cancel(cmd.JobID, cmd.Command)

					// Also cancel detached command / remediation script jobs: kills
					// the FULL process tree (systemctl stop / negative PGID on Unix,
					// taskkill /T /F on Windows) and marks the job 'cancelled'.
					detachedCanceled, detachedErr := detachedRunner.Cancel(cmd.JobID)
					if detachedErr != nil {
						log.Printf("[Agent] CANCEL_COMMAND detached cancel failed (job=%s): %v", cmd.JobID, detachedErr)
					}

					log.Printf("[Agent] Handling CANCEL_COMMAND (job=%s command=%s): canceled %d active SBOM collection(s), detached job canceled=%t",
						cmd.JobID, cmd.Command, canceled, detachedCanceled)
				}
			} else if base.Type == "START_DETACHED_COMMAND" {
				var cmd CommandEnvelope
				if err := json.Unmarshal(message, &cmd); err == nil {
					go func(envelope CommandEnvelope) {
						var res runner.DetachedResult

						if envelope.ScriptContent != "" || envelope.Shell != "" {
							// Remediation script execution: OS/shell validation,
							// SHA-256 re-verification, separate stdout/stderr logs,
							// immediate script cleanup, and a post-exit log upload.
							log.Printf("[Agent] Starting detached SCRIPT for Job %s (req=%s, os=%s shell=%s timeout=%ds): %s",
								envelope.JobID, envelope.RequestID, envelope.OsType, envelope.Shell, envelope.TimeoutSeconds, resolveScriptShellBin(envelope.Shell))
							res = detachedRunner.StartScript(runner.DetachedScriptRequest{
								JobID:               envelope.JobID,
								ScriptContent:       envelope.ScriptContent,
								ExpectedSha256:      envelope.ScriptSha256,
								OsType:              envelope.OsType,
								Shell:               envelope.Shell,
								TimeoutSeconds:      envelope.TimeoutSeconds,
								SeparateStreams:     envelope.SeparateStreams,
								CleanupScriptOnExit: envelope.CleanupScriptOnExit,
								RunHostID:           envelope.RunHostId,
								HostID:              envelope.HostId,
								UploadLogURL:        envelope.LogUploadUrl,
							})

							if res.Accepted && !res.AlreadyStarted && scriptUploader != nil {
								go scriptUploader.WatchAndUpload(ctx, envelope.JobID)
							}
						} else {
							log.Printf("[Agent] Starting detached command for Job %s (req=%s): %s %v", envelope.JobID, envelope.RequestID, envelope.Command, envelope.Args)
							res = detachedRunner.Start(envelope.JobID, envelope.Command, envelope.Args)
						}

						_ = writeJSON(newDetachedCommandResponse(cfg.NodeID, envelope, res))
					}(cmd)
				}
			} else if base.Type == "POLL_DETACHED_COMMAND" {
				var cmd CommandEnvelope
				if err := json.Unmarshal(message, &cmd); err == nil {
					go func(envelope CommandEnvelope) {
						res := detachedRunner.PollWithOffsets(
							envelope.JobID,
							envelope.LogOffset,
							envelope.StdoutOffset,
							envelope.StderrOffset,
							envelope.MaxBytes)
						_ = writeJSON(newDetachedCommandResponse(cfg.NodeID, envelope, res))
					}(cmd)
				}
			} else if base.Type == "ENROLL_TOKEN" {
				var enrollEnv EnrollTokenEnvelope
				if err := json.Unmarshal(message, &enrollEnv); err == nil {
					go func(envelope EnrollTokenEnvelope) {
						log.Printf("[Agent] Handling ENROLL_TOKEN (requestId=%s, tokenPrefix=%s)",
							envelope.RequestID, enroll.ExtractTokenPrefix(envelope.Token))

						// Validate nodeId matches if provided (case-insensitive:
						// GUIDs may arrive in any casing from different producers)
						if envelope.NodeID != "" && !strings.EqualFold(envelope.NodeID, cfg.NodeID) {
							log.Printf("[Agent] ENROLL_TOKEN nodeId mismatch (expected=%s, got=%s)", cfg.NodeID, envelope.NodeID)
							_ = writeJSON(EnrollTokenAckMessage{
								Type:      "ENROLL_TOKEN_ACK",
								RequestID: envelope.RequestID,
								Status:    "failed",
								Error:     "nodeId mismatch",
							})
							return
						}

						// Stage the token and schedule restart. The envelope's
						// hubUrl is empty for backend-issued remote enrollments
						// (the admin browser's request URL must never overwrite a
						// working --hub-url), so cfg.HubURL is passed as the
						// fallback for the Windows localized `sc.exe qc` rebuild
						// path only.
						if err := enroll.StageTokenAndScheduleRestartWithFallback(ctx, envelope.Token, envelope.HubURL, envelope.NodeID, cfg.HubURL); err != nil {
							log.Printf("[Agent] ENROLL_TOKEN staging failed: %v", err)
							_ = writeJSON(EnrollTokenAckMessage{
								Type:      "ENROLL_TOKEN_ACK",
								RequestID: envelope.RequestID,
								Status:    "failed",
								Error:     err.Error(),
							})
							return
						}

						// Send success ACK before restart executes
						log.Printf("[Agent] ENROLL_TOKEN staged successfully, restart scheduled")
						_ = writeJSON(EnrollTokenAckMessage{
							Type:      "ENROLL_TOKEN_ACK",
							RequestID: envelope.RequestID,
							Status:    "staged",
						})
					}(enrollEnv)
				}
			}
		}
	}()

	select {
	case <-ctx.Done():
		// Send normal closure frame
		writeMu.Lock()
		_ = conn.WriteMessage(websocket.CloseMessage, websocket.FormatCloseMessage(websocket.CloseNormalClosure, "agent stopping"))
		writeMu.Unlock()
		return nil
	case err := <-errChan:
		return err
	}
}

// newDetachedCommandResponse maps a DetachedResult onto the wire response for
// both legacy and separate-stream (remediation script) jobs.
func newDetachedCommandResponse(nodeID string, envelope CommandEnvelope, res runner.DetachedResult) DetachedCommandResponse {
	return DetachedCommandResponse{
		Type:             "DETACHED_COMMAND_RESPONSE",
		NodeID:           nodeID,
		RequestID:        envelope.RequestID,
		JobID:            envelope.JobID,
		Accepted:         res.Accepted,
		AlreadyStarted:   res.AlreadyStarted,
		State:            res.State,
		ExitCode:         res.ExitCode,
		NextLogOffset:    res.NextLogOffset,
		Lines:            res.Lines,
		Error:            res.Error,
		StdoutLines:      res.StdoutLines,
		StderrLines:      res.StderrLines,
		NextStdoutOffset: res.NextStdoutOffset,
		NextStderrOffset: res.NextStderrOffset,
		StdoutBytes:      res.StdoutBytes,
		StderrBytes:      res.StderrBytes,
		Canceled:         res.Canceled,
		TimedOut:         res.TimedOut,
	}
}

// resolveScriptShellBin is a display-only label for the dispatch log line.
func resolveScriptShellBin(shell string) string {
	switch strings.ToLower(strings.TrimSpace(shell)) {
	case "powershell":
		return "powershell.exe"
	case "pwsh":
		return "pwsh.exe"
	case "bash":
		return "bash"
	case "sh":
		return "sh"
	default:
		return shell
	}
}

func generateSessionID() string {
	var b [16]byte
	if _, err := cryptorand.Read(b[:]); err == nil {
		return hex.EncodeToString(b[:])
	}
	return fmt.Sprintf("%016x", time.Now().UnixNano())
}

// resolveAPIBaseURL returns the configured API base URL, falling back to the
// WebSocket hub URL with ws:// -> http:// and wss:// -> https:// translation.
func resolveAPIBaseURL(cfg *config.Config) string {
	if cfg.APIBaseURL != "" {
		return cfg.APIBaseURL
	}
	return sbom.DeriveAPIBaseURL(cfg.HubURL)
}

// newFrameEmitter returns a monotonic-sequence frame emitter for one job:
// every call writes a FRAME envelope through writeJSON with the next sequence
// id (the backend frames job logs by (job_id, sequence_id, stream_type,
// log_line, timestamp)). Pure wiring — unit-testable without a WebSocket.
func newFrameEmitter(cfg *config.Config, jobID string, writeJSON func(interface{}) error) func(streamType, line string) {
	var seq int64
	return func(streamType, line string) {
		seq++
		_ = writeJSON(FrameEnvelope{
			Type:   "FRAME",
			NodeID: cfg.NodeID,
			Frame: runner.Frame{
				JobID:      jobID,
				SequenceID: seq,
				StreamType: streamType,
				LogLine:    line,
				Timestamp:  time.Now().UTC(),
			},
		})
	}
}

// newSessionFrameWriter returns a writeJSON-compatible writer that routes
// messages through the reconnect-safe session writer (terminal system frames
// are buffered while disconnected and flushed on the next session) and falls
// back to the direct session writer when no session writer is bound.
func newSessionFrameWriter(sessionWriter *activeSessionWriter, writeJSON func(interface{}) error) func(interface{}) error {
	return func(v interface{}) error {
		if sessionWriter != nil {
			persist := false
			if fe, ok := v.(FrameEnvelope); ok && fe.Frame.StreamType == "system" {
				persist = true
			}
			return sessionWriter.WriteJSON(v, persist)
		}
		return writeJSON(v)
	}
}

// buildSBOMCollector builds the SBOM collector for one collect_sbom dispatch.
// Pure and unit-testable without a WebSocket session: it wires the
// dispatcher scan timeout ('--timeout-seconds'; 0 = NO deadline — only parent
// cancellation bounds the scan, per the unlimited-run contract the API
// dispatcher uses when it drops its own wall-clock budget), the operator
// excludes, and — when ANY chunking arg is present (HasChunkedSBOMArgs) —
// the chunked execution options (run id, chunk concurrency, roots/chunk-id
// filters, split-user-dirs, include-tier1). The returned bool reports whether
// the chunked runner (not the legacy monolithic scan) must execute.
func buildSBOMCollector(cfg *config.Config, args []string) (*sbom.Collector, sbom.ChunkRunOptions, bool) {
	scanTimeout := sbom.ParseScanTimeoutArgs(args)

	collector := &sbom.Collector{
		APIBaseURL:    resolveAPIBaseURL(cfg),
		NodeID:        cfg.NodeID,
		Token:         cfg.Token,
		Insecure:      cfg.Insecure,
		Timeout:       scanTimeout,
		ExtraExcludes: sbom.ParseExcludeArgs(args),
		// '--timeout-seconds 0' means unlimited: apply NO wall-clock timeout
		// (cancellation-only contexts) — every chunk of the chunked runner, and
		// the legacy whole-run scan alike, is bounded only by parent
		// cancellation.
		NoDeadline: scanTimeout == 0,
	}

	if !sbom.HasChunkedSBOMArgs(args) {
		return collector, sbom.ChunkRunOptions{}, false
	}

	opts := sbom.ParseChunkRunArgs(args)
	collector.ChunkRun = &opts
	return collector, opts, true
}

// runSBOMCollection executes the scoped syft SBOM collector for the
// "collect_sbom" command and streams progress/completion frames back to the
// backend using the same frame protocol as procRunner (the server completes
// the command on a system frame containing "completed successfully" or
// "Process error"). When the dispatcher passes any chunking arg, the chunked
// runner (CollectChunked) executes instead of the legacy monolithic scan.
func runSBOMCollection(
	ctx context.Context,
	cfg *config.Config,
	jobID string,
	args []string,
	writeJSON func(interface{}) error,
) {
	emit := newFrameEmitter(cfg, jobID, writeJSON)

	// The API dispatcher passes the global SBOM scan timeout as
	// '--timeout-seconds <N>' (0 = unlimited) and operator-configured extra
	// excludes as repeatable '--exclude <pattern>' args; older dispatchers send
	// neither and the collector keeps its compiled-in defaults (backward
	// compatible wire).
	scanTimeout := sbom.ParseScanTimeoutArgs(args)
	if scanTimeout != sbom.DefaultTimeout {
		emit("stdout", fmt.Sprintf("[SBOM] Scan timeout: %s", scanTimeout))
	}

	extraExcludes := sbom.ParseExcludeArgs(args)
	if len(extraExcludes) > 0 {
		emit("stdout", fmt.Sprintf("[SBOM] Extra excludes: %d pattern(s)", len(extraExcludes)))
	}

	collector, chunkOpts, chunked := buildSBOMCollector(cfg, args)

	if chunked {
		runChunkedSBOM(ctx, collector, chunkOpts, emit)
		return
	}

	result, err := collector.CollectAndUpload(ctx, emit)
	if err != nil {
		if errors.Is(err, context.Canceled) {
			// Operator cancellation: the backend converges the host to 'Cancelled'.
			// Emit the matching sentinel (contains "cancelled by operator") instead
			// of a generic failure so the status never flips to 'Failed'.
			emit("system", "Process error: SBOM collection cancelled by operator")
			return
		}
		emit("system", fmt.Sprintf("Process error: SBOM collection failed: %v", err))
		return
	}

	emit("system", fmt.Sprintf("Process completed successfully with code 0 (syft %s, %d components, %d bytes compressed)",
		result.SyftVersion, result.PackageCount, result.CompressedBytes))
}

// runChunkedSBOM runs the chunked SBOM execution path (the dispatcher passed
// chunking args) and frames the terminal system message the backend uses to
// complete the job. Individual chunk failures never fail the run: they are
// reported through the per-chunk metadata uploads and the summary frame.
func runChunkedSBOM(
	ctx context.Context,
	collector *sbom.Collector,
	opts sbom.ChunkRunOptions,
	emit func(streamType, line string),
) {
	emit("stdout", fmt.Sprintf("[SBOM] Chunked execution: run-id=%s concurrency=%d roots=%d chunk-ids=%d split-user-dirs=%t include-tier1=%t",
		opts.RunID, opts.ChunkConcurrency, len(opts.Roots), len(opts.ChunkIDs), opts.SplitUserDirs, opts.IncludeTier1))

	summary, err := collector.CollectChunked(ctx, emit)
	if err != nil {
		if errors.Is(err, context.Canceled) {
			// Operator cancellation: emit the cancel sentinel (see runSBOMCollection).
			emit("system", "Process error: SBOM collection cancelled by operator")
			return
		}
		emit("system", fmt.Sprintf("Process error: chunked SBOM collection failed: %v", err))
		return
	}

	// Cross-replica cancel race guard: CollectChunked returns (summary, nil)
	// when the RUN context was cancelled (chunks are reported Skipped, the
	// finalize report is skipped, and the dispatcher/reaper converge the run).
	// Without this check the success frame below would tell the dispatcher the
	// run SUCCEEDED, overwriting a peer replica's persisted 'Cancelled' status.
	if ctx.Err() != nil {
		emit("system", "Process error: SBOM collection cancelled by operator")
		return
	}

	emit("system", fmt.Sprintf("Process completed successfully with code 0 (chunked SBOM run %s: %s, %d/%d chunks succeeded, %d timed out, %d skipped, %d skipped paths, %d warnings)",
		summary.RunID, summary.Overall, summary.SucceededChunks, summary.TotalChunks,
		summary.TimedOutChunks, summary.SkippedChunks, summary.SkippedPathsCount, summary.WarningCount))
}

// inventoryCollectionTimeout bounds one Tier 1 OS inventory collection
// (on-demand command or startup/cadence run). Tier 1 is seconds, not minutes;
// the bound only guards a hung package-manager database query.
const inventoryCollectionTimeout = 5 * time.Minute

// runInventoryCollection executes the on-demand Tier 1 OS inventory collection
// for the 'collect_inventory' command: it gathers the snapshot with the host's
// native package managers and uploads the gzipped JSON to
// POST {apiBase}/api/v1/agents/{nodeId}/inventory (Bearer node token, bounded
// retries — the same auth/retry pattern as the SBOM upload), then frames the
// terminal system message the backend uses to complete the job (same frame
// protocol as collect_sbom).
func runInventoryCollection(
	ctx context.Context,
	cfg *config.Config,
	jobID string,
	writeJSON func(interface{}) error,
) {
	emit := newFrameEmitter(cfg, jobID, writeJSON)

	if err := sbom.RunTier1Inventory(ctx, resolveAPIBaseURL(cfg), cfg.NodeID, cfg.Token, cfg.Insecure, emit); err != nil {
		if errors.Is(err, context.Canceled) {
			emit("system", "Process error: OS inventory collection cancelled")
			return
		}
		emit("system", fmt.Sprintf("Process error: OS inventory collection failed: %v", err))
		return
	}
	emit("system", "Process completed successfully with code 0 (Tier 1 OS inventory uploaded)")
}

// collectInventory runs the Tier 1 OS inventory collection for the startup +
// cadence path: there is no job session to frame, so progress/completion is
// logged; failures never crash the agent loop.
func collectInventory(ctx context.Context, cfg *config.Config) {
	runCtx, cancel := context.WithTimeout(ctx, inventoryCollectionTimeout)
	defer cancel()

	if err := sbom.RunTier1Inventory(runCtx, resolveAPIBaseURL(cfg), cfg.NodeID, cfg.Token, cfg.Insecure,
		func(streamType, line string) { log.Printf("[Agent] %s", line) }); err != nil {
		log.Printf("[Agent] Tier 1 OS inventory collection failed: %v", err)
	}
}

func sendHeartbeat(
	cfg *config.Config,
	hostname string,
	sessionID string,
	collector metrics.Collector,
	pkgCache *PackageCache,
	hwCache *HardwareCache,
	licenseCache *LicenseCache,
	writeFn func(interface{}) error,
) error {
	m, _ := collector.Collect()
	pkg := pkgCache.Get()
	hw := hwCache.Get()
	lic := licenseCache.Get()

	pkgManager := ""
	if pkg != nil {
		pkgManager = pkg.PackageManager
	}

	payload := HeartbeatPayload{
		Type:           "HEARTBEAT",
		NodeID:         cfg.NodeID,
		Hostname:       hostname,
		AgentVersion:   cfg.Version,
		KernelVersion:  collector.KernelVersion(),
		BootID:         collector.BootID(),
		SessionID:      sessionID,
		Capabilities:   []string{"detached_commands", "boot_id", "enroll_token"},
		PendingReboot:  collector.IsRebootRequired(),
		PackageManager: pkgManager,
		Metrics:        m,
		PackageSummary: pkg,
		Hardware:       hw,
		WindowsLicense: lic,
	}

	return writeFn(payload)
}

func runTestMetrics(collector metrics.Collector, pkgInspector packages.Inspector, hwInspector hardware.Inspector) {
	m, err := collector.Collect()
	if err != nil {
		log.Printf("Metrics collection error: %v", err)
	}

	pkg, err := pkgInspector.Inspect(context.Background())
	if err != nil {
		log.Printf("Package inspection error: %v", err)
	}

	hw, err := hwInspector.Inspect(context.Background())
	if err != nil {
		log.Printf("Hardware inspection error: %v", err)
	}

	output := map[string]interface{}{
		"agentVersion":   Version,
		"kernelVersion":  collector.KernelVersion(),
		"bootId":         collector.BootID(),
		"pendingReboot":  collector.IsRebootRequired(),
		"metrics":        m,
		"packageSummary": pkg,
		"hardware":       hw,
	}

	jsonBytes, _ := json.MarshalIndent(output, "", "  ")
	fmt.Println(string(jsonBytes))
}
