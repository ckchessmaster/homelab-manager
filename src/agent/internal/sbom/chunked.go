package sbom

import (
	"bufio"
	"compress/gzip"
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"mime/multipart"
	"net/http"
	"net/textproto"
	"net/url"
	"os"
	"runtime"
	"sort"
	"strings"
	"sync"
	"time"

	"controlplane-agent/internal/packages"
)

// Chunked SBOM execution (Tier 2, v1 wire contract).
//
// The monolithic `syft dir:C:\` scan is replaced by a bounded worker pool
// over deterministic chunk roots. For each chunk:
//  1. progress frame '[SBOM] [chunk <id>] Starting <root>...'
//  2. pre-flight safety scan (Windows) + chunk-root-relative exclude
//     translation of the baseline lists
//  3. `syft dir:<chunkRoot> -o cyclonedx-json` in the dedicated scratch dir
//     at low priority, per-chunk timeout (0 = no deadline)
//  4. IMMEDIATE multipart upload to POST {apiBaseURL}/api/v1/agents/{nodeId}/
//     sbom/chunks — even when the chunk timed out or failed (metadata-only
//     report when no SBOM bytes were produced). Chunk uploads NEVER carry
//     finalize=true: a concurrent worker pool completes chunks out of plan
//     order, so tagging any single chunk to finalize could merge before slow
//     siblings persist their payloads.
//  5. After the worker pool DRAINS (every chunk scanned AND its upload
//     attempted — success, failure, timeout, or skip), exactly ONE
//     finalize-only report is POSTed to the same endpoint: a multipart body
//     with ONLY the plain 'metadata' form field (finalize=true, expectedChunks,
//     optional errorSummary — no chunkId, no sbom part) triggers the
//     server-side merge/rollup. It is sent even when chunks failed/timed out,
//     and even when zero chunks uploaded (the server marks the run Failed);
//     it is NOT sent when the run context was cancelled (the dispatcher/
//     reaper converges cancelled runs instead).
//  6. scratch cleanup in defer; a failed chunk NEVER aborts siblings.
//
// Backward compatibility: with no chunking args the dispatcher keeps the
// legacy CollectAndUpload path unchanged.

// Chunk statuses (metadata contract; the backend binds these exact strings).
const (
	ChunkStatusCompleted = "Completed"
	ChunkStatusPartial   = "Partial"
	ChunkStatusTimedOut  = "TimedOut"
	ChunkStatusFailed    = "Failed"
	ChunkStatusSkipped   = "Skipped"
)

// maxChunkErrorSummaryLen bounds the errorSummary metadata field.
const maxChunkErrorSummaryLen = 512

// maxComponentParseBytes caps the post-scan CycloneDX component count: above
// this uncompressed size the count is skipped (0) rather than buffering a
// huge document in RAM.
const maxComponentParseBytes int64 = 256 * 1024 * 1024

// pipeReaderDrainGrace bounds how long the scan timeout path waits for the
// stdout/stderr pipe readers to reach EOF after the scan context fires. The
// process-group kill (cmd.Cancel) makes stragglers EOF within milliseconds;
// the grace only matters for a child that escaped the process group (setsid)
// and would otherwise block the timeout path indefinitely.
const pipeReaderDrainGrace = 2 * time.Second

// pipeScanResults carries the joined outcome of the syft stdout/stderr pipe
// readers for one chunk scan.
type pipeScanResults struct {
	streamErr  error
	stderrText string
}

// ChunkRunSummary is the outcome of one chunked SBOM run.
type ChunkRunSummary struct {
	RunID             string
	TotalChunks       int
	SucceededChunks   int
	FailedChunks      int
	TimedOutChunks    int
	SkippedChunks     int
	SkippedPathsCount int
	WarningCount      int
	// UploadFailedChunks counts chunks whose report NEVER reached the server
	// (transport error, non-retryable rejection, or exhausted retries). They
	// are excluded from SucceededChunks even when syft exited 0 — a chunk that
	// did not persist did not succeed.
	UploadFailedChunks int
	// LastUploadError is the first chunk upload error observed (carried into
	// the finalize-only report's errorSummary so the server surfaces the real
	// HTTP/transport failure instead of a generic rollup fallback).
	LastUploadError string
	// Overall is 'Completed' (all chunks succeeded), 'Partial' (some
	// succeeded), or 'Failed' (none succeeded).
	Overall string
}

// chunkMetadata is the multipart 'metadata' part payload (exact wire contract).
//
// Field audit (backend binds SbomChunkUploadMetadata with System.Text.Json):
//   - RunID is a Guid? on the backend: the zero value MUST be omitted, because
//     the literal "" fails Guid? deserialization (HTTP 400). Hence omitempty.
//   - StartedAt/CompletedAt are DateTimeOffset? and are GUARANTEED non-empty
//     (every upload path formats time.Now().UTC() with RFC3339), so "" can
//     never reach the wire.
//   - Numeric fields (DurationMs, CompressedBytes, UncompressedBytes,
//     ComponentCount, SkippedPathsCount, WarningCount, ExpectedChunks)
//     serialize zero as 0, which deserializes cleanly into long/int.
//   - String fields serialize "" for the zero value, valid for string?.
//   - SampleWarnings/DynamicExcludes are normalized to [] (never nil) by
//     uploadChunkResult, so they serialize as [] rather than null.
//   - Finalize is ALWAYS false on chunk uploads (uploadChunkResult pins it):
//     the run merge is triggered exclusively by the separate finalize-only
//     report (finalizeMetadata / uploadFinalizeReport), because a concurrent
//     worker pool completes chunks out of plan order.
type chunkMetadata struct {
	RunID                   string   `json:"runId,omitempty"`
	ChunkID                 string   `json:"chunkId"`
	RootPath                string   `json:"rootPath"`
	Status                  string   `json:"status"`
	StartedAt               string   `json:"startedAt"`
	CompletedAt             string   `json:"completedAt"`
	DurationMs              int64    `json:"durationMs"`
	CompressedBytes         int64    `json:"compressedBytes"`
	UncompressedBytes       int64    `json:"uncompressedBytes"`
	ComponentCount          int      `json:"componentCount"`
	SkippedPathsCount       int      `json:"skippedPathsCount"`
	WarningCount            int      `json:"warningCount"`
	SampleWarnings          []string `json:"sampleWarnings"`
	ErrorSummary            string   `json:"errorSummary"`
	SyftVersion             string   `json:"syftVersion"`
	DynamicExcludes         []string `json:"dynamicExcludes"`
	DefenderExclusionStatus string   `json:"defenderExclusionStatus"`
	Finalize                bool     `json:"finalize"`
	ExpectedChunks          int      `json:"expectedChunks"`
}

// finalizeMetadata is the 'metadata' part payload of the finalize-only report
// (new wire contract; see uploadFinalizeReport). Sent exactly once per chunked
// run AFTER the worker pool drains, to trigger the server-side merge/rollup:
//   - No ChunkID field at all: the backend treats a finalize-only report (no
//     chunkId) as a pure merge/rollup trigger, never a chunk report.
//   - RunID is omitempty for the same Guid? wire reason as chunkMetadata:
//     the literal "" would fail backend deserialization.
//   - ErrorSummary is omitempty: omitted when every chunk succeeded,
//     populated with the bounded run-level summary otherwise.
type finalizeMetadata struct {
	RunID          string `json:"runId,omitempty"`
	Finalize       bool   `json:"finalize"`
	ExpectedChunks int    `json:"expectedChunks"`
	ErrorSummary   string `json:"errorSummary,omitempty"`
}

// chunkReport is the internal per-chunk outcome used for the summary frame.
type chunkReport struct {
	ChunkID           string
	Status            string
	CompressedBytes   int64
	UncompressedBytes int64
	SkippedPathsCount int
	WarningCount      int
	SampleWarnings    []string
	DynamicExcludes   []string
	Err               error
	// UploadFailed is true when the chunk report never reached the server
	// (upload transport error, rejection, or exhausted retries), regardless of
	// the syft scan outcome.
	UploadFailed bool
	// UploadError is the descriptive upload failure (empty when UploadFailed
	// is false).
	UploadError string
}

// CollectChunked runs the chunked SBOM collection for the options carried on
// c.ChunkRun. It returns the run summary; individual chunk failures never
// fail the run (they are reported through chunk metadata + the summary).
func (c *Collector) CollectChunked(ctx context.Context, onFrame func(streamType, line string)) (*ChunkRunSummary, error) {
	if c.APIBaseURL == "" {
		return nil, fmt.Errorf("no API base URL configured for SBOM upload")
	}
	if c.NodeID == "" {
		return nil, fmt.Errorf("no node id configured for SBOM upload")
	}
	opts := c.ChunkRun
	if opts == nil {
		opts = &ChunkRunOptions{ChunkConcurrency: 1}
	}

	syftPath, err := c.resolvedSyftPath(ctx, onFrame)
	if err != nil {
		return nil, err
	}
	syftVersion, err := c.detectVersionAtPath(ctx, syftPath)
	if err != nil {
		return nil, err
	}
	onFrame("stdout", fmt.Sprintf("[SBOM] Detected syft %s", syftVersion))

	// Tier 1 fast OS inventory piggyback (best-effort, never fatal).
	if opts.IncludeTier1 {
		c.runTier1Inventory(ctx, onFrame)
	}

	// Dynamic mount excludes (Linux: /proc/mounts) also keep top-level mount
	// roots out of the PLAN: a chunk rooted at an excluded mount would have its
	// own-root exclude dropped by TranslateExcludesForChunk and be scanned in
	// full. No-op on Windows (DynamicMountExcludes returns nil there).
	plan, planWarnings := PlanChunks(runtime.GOOS, PlanOptions{
		ChunkIDs:           opts.ChunkIDs,
		Roots:              opts.Roots,
		SplitUserDirs:      opts.SplitUserDirs,
		MountExcludedRoots: excludedTopLevelMounts(DynamicMountExcludes(onFrame)),
	})
	for _, warning := range planWarnings {
		onFrame("stderr", "[SBOM] Chunk plan warning: "+warning)
	}
	if len(plan) == 0 {
		onFrame("stderr", "[SBOM] Chunk plan is empty; nothing to scan")
		return &ChunkRunSummary{RunID: opts.RunID, Overall: ChunkStatusCompleted}, nil
	}
	onFrame("stdout", fmt.Sprintf("[SBOM] Chunked scan plan: %d chunk(s), concurrency %d", len(plan), opts.ChunkConcurrency))

	// Defender exclusion telemetry (read-only; once per run).
	defenderStatus := CheckDefenderExclusionStatus(ctx, EnsureScratchDir())

	scratchDir := EnsureScratchDir()

	concurrency := opts.ChunkConcurrency
	if concurrency < 1 {
		concurrency = 1
	}
	if concurrency > len(plan) {
		concurrency = len(plan)
	}

	// Chunk queue: the DETERMINISTIC plan order is preserved for scanning, but
	// chunk uploads NEVER carry finalize=true. With a concurrent worker pool
	// chunks COMPLETE out of plan order (and uploads interleave), so tagging
	// the last-PLANNED chunk to finalize could trigger a premature server-side
	// merge before slower siblings persist their payloads — leaving the run
	// stuck at Partial even when every chunk succeeds. Instead, after the pool
	// drains (every chunk scanned AND its upload attempted), exactly ONE
	// finalize-only report (uploadFinalizeReport) triggers the merge.
	chunkQueue := make(chan Chunk, len(plan))
	for _, chunk := range plan {
		chunkQueue <- chunk
	}
	close(chunkQueue)

	var (
		mu      sync.Mutex
		reports []chunkReport
	)

	var workers sync.WaitGroup
	workers.Add(concurrency)
	for i := 0; i < concurrency; i++ {
		go func() {
			defer workers.Done()
			for chunk := range chunkQueue {
				report := c.runChunk(ctx, syftPath, syftVersion, scratchDir, opts, chunk, len(plan), defenderStatus, onFrame)

				mu.Lock()
				reports = append(reports, report)
				mu.Unlock()
			}
		}()
	}
	workers.Wait()

	summary := summarizeChunkRun(opts.RunID, plan, reports)

	// Finalize protocol: the pool has fully drained (every chunk scanned AND
	// its upload attempted), so the single finalize-only report can safely
	// trigger the server-side merge/rollup. Sent synchronously (with bounded
	// retries) BEFORE the summary frame so the command does not return before
	// the server has converged the run.
	finalize := c.uploadFinalizeReport(ctx, opts, len(plan), runErrorSummary(summary), onFrame)

	overallLine := fmt.Sprintf("[SBOM] Chunked SBOM run %s: %s (%d/%d chunks succeeded, %d skipped paths, %d warnings)",
		summary.RunID, summary.Overall, summary.SucceededChunks, summary.TotalChunks,
		summary.SkippedPathsCount, summary.WarningCount)
	if summary.Overall == ChunkStatusFailed {
		onFrame("stderr", overallLine)
	} else {
		onFrame("stdout", overallLine)
	}

	// Convergence contract (review fix): a chunked run must NOT report success
	// when the server-side rollup failed or the finalize report could not be
	// delivered — otherwise SbomCollectionDispatcher.RunAsync would overwrite
	// the server's persisted Failed status (and its diagnostic error) back to
	// Succeeded, masking the failure. Cancellation is NOT an error (the run was
	// cancelled deliberately; the dispatcher/reaper converge it, and the
	// operator's cancel sentinel wins over any run-failure framing).
	if ctx.Err() != nil {
		return summary, nil
	}

	if finalize.Err != nil {
		return summary, fmt.Errorf("chunked SBOM run %s finalize report undelivered: %w", opts.RunID, finalize.Err)
	}

	if finalize.Sent && finalize.OverallStatus == ChunkStatusFailed {
		return summary, fmt.Errorf("chunked SBOM run %s finalized as %s on the server (chunk rollup %s)",
			opts.RunID, ChunkStatusFailed, summary.Overall)
	}

	if summary.Overall == ChunkStatusFailed && !finalize.Sent {
		// Report skipped (cancelled) or undelivered while every chunk failed:
		// surface the run failure even without a server verdict.
		return summary, fmt.Errorf("chunked SBOM run %s failed: %s", opts.RunID, runErrorSummary(summary))
	}

	return summary, nil
}

// summarizeChunkRun folds per-chunk reports into the run summary.
func summarizeChunkRun(runID string, plan []Chunk, reports []chunkReport) *ChunkRunSummary {
	summary := &ChunkRunSummary{
		RunID:       runID,
		TotalChunks: len(plan),
	}
	for _, report := range reports {
		summary.SkippedPathsCount += report.SkippedPathsCount
		summary.WarningCount += report.WarningCount

		if report.UploadFailed {
			// The chunk report never reached the server (transport error,
			// rejection, or exhausted retries): it did not persist, so even
			// when syft exited 0 it must NOT count as a succeeded chunk —
			// otherwise the run rolls up to a false 'Completed' while zero
			// chunks were stored.
			summary.UploadFailedChunks++
			if summary.LastUploadError == "" {
				summary.LastUploadError = report.UploadError
			}
		}

		switch report.Status {
		case ChunkStatusCompleted, ChunkStatusPartial:
			if !report.UploadFailed {
				summary.SucceededChunks++
			}
		case ChunkStatusTimedOut:
			summary.TimedOutChunks++
		case ChunkStatusSkipped:
			summary.SkippedChunks++
		default:
			summary.FailedChunks++
		}
	}

	switch {
	case summary.SucceededChunks == summary.TotalChunks && summary.TotalChunks > 0:
		summary.Overall = ChunkStatusCompleted
	case summary.SucceededChunks > 0:
		summary.Overall = ChunkStatusPartial
	default:
		summary.Overall = ChunkStatusFailed
	}
	return summary
}

// runChunk executes ONE chunk end to end (scan + immediate upload) and always
// returns a report; it never panics and never aborts sibling chunks. Chunk
// uploads never finalize the run (the post-drain finalize-only report does).
func (c *Collector) runChunk(
	ctx context.Context,
	syftPath, syftVersion, scratchDir string,
	opts *ChunkRunOptions,
	chunk Chunk,
	expectedChunks int,
	defenderStatus string,
	onFrame func(streamType, line string),
) chunkReport {
	report := chunkReport{ChunkID: chunk.ID, Status: ChunkStatusFailed}
	startedAt := time.Now().UTC()

	onFrame("stdout", fmt.Sprintf("[SBOM] [chunk %s] Starting %s...", chunk.ID, chunk.Root))

	if err := ctx.Err(); err != nil {
		report.Status = ChunkStatusSkipped
		report.Err = err
		if uploadErr := c.uploadChunkResult(ctx, opts, chunk, expectedChunks, syftVersion, defenderStatus,
			startedAt, startedAt, "", report, onFrame); uploadErr != nil {
			report.UploadFailed = true
			report.UploadError = uploadErr.Error()
		}
		return report
	}

	// UTC is REQUIRED here (not the host's local zone): the backend persists
	// StartedAt/CompletedAt into PostgreSQL 'timestamp with time zone', which
	// rejects non-zero DateTimeOffset offsets (Npgsql ArgumentException — every
	// chunk upload 500'd on -05:00/-08:00 Windows hosts before this fix).
	chunkStart := time.Now().UTC()

	// Per-chunk scratch dir (TMP/TEMP/TMPDIR pin syft's scratch files here);
	// cleaned in defer regardless of outcome/cancellation.
	scratchSub, scratchErr := scratchSubdirForChunk(scratchDir, chunk.ID)
	if scratchErr != nil {
		onFrame("stderr", fmt.Sprintf("[SBOM] [chunk %s] %v", chunk.ID, scratchErr))
	} else {
		defer func() { _ = os.RemoveAll(scratchSub) }()
	}

	// Chunk-root-relative excludes: baseline lists re-rooted for this chunk,
	// plus (Windows) the pre-flight safety scan, plus (Linux) dynamic mount
	// excludes translated relative to the chunk root, plus validated operator
	// extras.
	excludes, dynamicExcludes, preflight := c.chunkExcludes(ctx, chunk, onFrame)

	scanCtx := ctx
	var cancel context.CancelFunc
	if !c.NoDeadline {
		scanCtx, cancel = context.WithTimeout(ctx, c.timeout())
		defer cancel()
	}

	tmpPath, rawBytes, compressedBytes, stderrText, scanErr := c.scanChunkToTempFile(
		scanCtx, syftPath, chunk.Root, excludes, scratchSub, onFrame)

	completedAt := time.Now().UTC()
	warnings := parseSyftWarnings(stderrText)
	report.SkippedPathsCount = warnings.SkippedPathsCount + preflight.SkippedPathsCount
	report.WarningCount = warnings.WarningCount
	report.SampleWarnings = mergeWarningSamples(preflight.Warnings, warnings.Samples)

	status := ChunkStatusCompleted
	hasSBOM := scanErr == nil && tmpPath != "" && compressedBytes > 0

	switch {
	case scanErr == nil:
		status = ChunkStatusCompleted
	case errors.Is(scanCtx.Err(), context.DeadlineExceeded) && !errors.Is(ctx.Err(), context.Canceled):
		status = ChunkStatusTimedOut
	case errors.Is(ctx.Err(), context.Canceled):
		// Operator cancellation mid-chunk: the chunk never completed, so it
		// is reported as skipped rather than failed.
		status = ChunkStatusSkipped
	default:
		status = ChunkStatusFailed
	}

	// A chunk that produced no SBOM bytes uploads metadata-only (spec: even
	// timed-out/failed chunks are reported immediately).
	if !hasSBOM {
		tmpPath = ""
		rawBytes = 0
	}

	report.Status = status
	report.Err = scanErr
	report.CompressedBytes = compressedBytes
	report.UncompressedBytes = rawBytes
	report.DynamicExcludes = dynamicExcludes

	if uploadErr := c.uploadChunkResult(ctx, opts, chunk, expectedChunks, syftVersion, defenderStatus,
		chunkStart, completedAt, tmpPath, report, onFrame); uploadErr != nil {
		report.UploadFailed = true
		report.UploadError = uploadErr.Error()
	}

	return report
}

// chunkExcludes builds the syft --exclude list for one chunk: the baseline
// per-OS list translated chunk-root-relative, the pre-flight safety excludes
// (Windows), dynamic mount excludes translated for the chunk (Linux), and the
// validated operator extras (also translated). Invalid operator patterns warn
// and are skipped WITHOUT aborting the chunk. The dynamic excludes are also
// returned so the chunk metadata can report them.
func (c *Collector) chunkExcludes(ctx context.Context, chunk Chunk, onFrame func(streamType, line string)) (excludes, dynamicExcludes []string, preflight preflightResult) {
	rootRel := ChunkRootRelativity(chunk.Root, runtime.GOOS)

	base := TranslateExcludesForChunk(SelectExcludes(runtime.GOOS), rootRel)
	dynamic := TranslateExcludesForChunk(DynamicMountExcludes(onFrame), rootRel)

	if runtime.GOOS == "windows" {
		preflight = preflightScanChunkRoot(ctx, chunk.Root, onFrame)
	}

	merged := make([]string, 0, len(base)+len(dynamic)+len(preflight.Excludes)+len(c.ExtraExcludes))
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

	for _, pattern := range base {
		add(pattern)
	}
	for _, pattern := range dynamic {
		add(pattern)
		dynamicExcludes = append(dynamicExcludes, pattern)
	}
	for _, pattern := range preflight.Excludes {
		add(pattern)
	}
	for _, raw := range c.ExtraExcludes {
		pattern, err := ValidateExcludePattern(raw)
		if err != nil {
			onFrame("stderr", fmt.Sprintf("[SBOM] Skipping invalid exclude pattern %q: %v", raw, err))
			continue
		}
		for _, translated := range TranslateExcludesForChunk([]string{pattern}, rootRel) {
			add(translated)
		}
	}

	return merged, dynamicExcludes, preflight
}

// scanChunkToTempFile runs the syft scan for ONE chunk root into a gzipped
// temp file inside the chunk scratch dir, at low process priority, capturing
// stderr for warning parsing. Mirrors scanToTempFile's two-phase streaming
// invariant (no HTTP request open during the scan; uncompressed SBOM never
// buffered in RAM).
func (c *Collector) scanChunkToTempFile(
	ctx context.Context,
	syftPath, chunkRoot string,
	excludes []string,
	scratchSub string,
	onFrame func(streamType, line string),
) (tmpPath string, rawBytes, compressedBytes int64, stderrText string, err error) {
	if scratchSub == "" {
		scratchSub = os.TempDir()
	}

	tmpFile, err := os.CreateTemp(scratchSub, "controlplane-sbom-chunk-*.cdx.json.gz")
	if err != nil {
		return "", 0, 0, "", fmt.Errorf("failed to create chunk SBOM temp file: %w", err)
	}
	tmpPath = tmpFile.Name()
	tempFilePath := tmpFile.Name()
	removeTmp := true
	defer func() {
		if removeTmp {
			_ = os.Remove(tempFilePath)
		}
	}()

	args := []string{"scan", "dir:" + chunkRoot, "-o", "cyclonedx-json"}
	for _, exclude := range excludes {
		args = append(args, "--exclude", exclude)
	}

	cmd := buildSyftCommand(ctx, syftPath, args)
	cmd.WaitDelay = 10 * time.Second
	// On timeout/cancellation kill the ENTIRE syft process group (on Unix
	// buildSyftCommand puts syft in its own process group), not just the direct
	// nice/ionice child: a wrapped or forked syft must never outlive the scan
	// budget holding the stdout/stderr pipes open. CommandContext invokes
	// Cancel exactly once when the context fires; WaitDelay stays as the
	// backstop for a child that ignores the kill.
	cmd.Cancel = func() error { return killProcessTree(cmd) }
	cmd.Dir = scratchSub
	cmd.Env = append(os.Environ(),
		"SYFT_CHECK_FOR_APP_UPDATE=false",
		"SYFT_FILE_METADATA_SELECTION=none",
	)
	cmd.Env = append(cmd.Env, syftScratchEnv(scratchSub)...)

	stdout, err := cmd.StdoutPipe()
	if err != nil {
		return "", 0, 0, "", fmt.Errorf("failed to acquire syft stdout pipe: %w", err)
	}
	stderr, err := cmd.StderrPipe()
	if err != nil {
		return "", 0, 0, "", fmt.Errorf("failed to acquire syft stderr pipe: %w", err)
	}

	if err := cmd.Start(); err != nil {
		return "", 0, 0, "", fmt.Errorf("failed to start syft: %w", err)
	}

	// Continuous stderr drain into the tail ring (pipe-deadlock invariant).
	stderrDone := make(chan string, 1)
	go func() {
		tb := newTailBuffer(tailBufferSize)
		_, _ = io.Copy(tb, stderr)
		stderrDone <- strings.TrimSpace(tb.String())
	}()

	// stdout -> raw counter -> gzip -> compressed counter -> capped temp file.
	rawCounter := &byteCounter{}
	compressedCounter := &byteCounter{}
	limited := &limitedWriter{w: io.MultiWriter(tmpFile, compressedCounter), left: c.maxCompressedBytes()}
	gz := gzip.NewWriter(limited)

	streamDone := make(chan error, 1)
	go func() {
		_, copyErr := io.Copy(gz, io.TeeReader(stdout, rawCounter))
		if copyErr != nil {
			// Kill the whole syft process group when the cap tripped (or the
			// stream broke) instead of letting it scan into a failed writer.
			_ = killProcessTree(cmd)
			streamDone <- copyErr
			return
		}
		if closeErr := gz.Close(); closeErr != nil {
			streamDone <- fmt.Errorf("gzip compression failed: %w", closeErr)
			return
		}
		streamDone <- nil
	}()

	// Join the pipe readers, BOUNDED by the scan context. When the context
	// fires, the Cancel hook above kills the whole process group, so every
	// pipe writer dies and the readers reach EOF within milliseconds. A child
	// that escaped the process group (setsid) could still hold the pipes open;
	// the bounded grace below abandons the readers instead of blocking the
	// timeout path past the scan budget — a hung syft wrapped by nice/ionice
	// must never wedge the chunk runner (the old unbounded join before
	// cmd.Wait() also defeated WaitDelay, whose pipe-closing backstop only
	// applies to exec's OWN copying goroutines, never StdoutPipe readers).
	pipeResults := make(chan pipeScanResults, 1)
	go func() {
		sErr := <-streamDone
		sText := <-stderrDone
		pipeResults <- pipeScanResults{streamErr: sErr, stderrText: sText}
	}()

	var streamErr error
	select {
	case res := <-pipeResults:
		streamErr = res.streamErr
		stderrText = res.stderrText
	case <-ctx.Done():
		// Grace: the group kill makes stragglers EOF promptly; keep the stderr
		// tail for timeout diagnostics, then abandon the readers (their
		// goroutines exit on their own once Wait closes the pipes).
		select {
		case res := <-pipeResults:
			streamErr = res.streamErr
			stderrText = res.stderrText
		case <-time.After(pipeReaderDrainGrace):
		}
	}

	waitErr := cmd.Wait()
	closeErr := tmpFile.Close()

	// Atomic reads: on the abandoned-reader path a stream goroutine may still
	// be counting into these writers.
	rawBytes = atomicCount(rawCounter)
	compressedBytes = atomicCount(compressedCounter)

	// Error precedence: parent cancellation first (the cancel sentinel path),
	// then cap breach, then the real scan outcome.
	if ctx.Err() != nil {
		return "", 0, 0, stderrText, ctx.Err()
	}
	if errors.Is(streamErr, errCompressedSizeLimitExceeded) {
		return "", 0, 0, stderrText, fmt.Errorf("SBOM compressed payload exceeds %d byte cap", c.maxCompressedBytes())
	}
	if streamErr != nil {
		return "", 0, 0, stderrText, fmt.Errorf("syft output stream failed: %w", streamErr)
	}
	if waitErr != nil {
		msg := fmt.Sprintf("syft scan failed: %v", waitErr)
		if stderrText != "" {
			msg += ": " + tailForError(stderrText, 512)
		}
		return "", 0, 0, stderrText, errors.New(msg)
	}
	if closeErr != nil {
		return "", 0, 0, stderrText, fmt.Errorf("failed to finalize chunk SBOM temp file: %w", closeErr)
	}

	removeTmp = false
	return tmpPath, rawBytes, compressedBytes, stderrText, nil
}

// uploadChunkResult POSTs one chunk's metadata (and gzipped SBOM bytes when
// available) to /api/v1/agents/{nodeId}/sbom/chunks as multipart/form-data,
// with bounded retries. Failures are logged as frames and never abort the run.
// Chunk uploads NEVER carry finalize=true (the wire contract pins Finalize to
// false): the run merge is triggered exclusively by the post-drain
// finalize-only report (uploadFinalizeReport).
//
// The returned error reports whether the chunk report REACHED the server:
// nil on HTTP 200/201/202; a descriptive error on body/request build failure,
// non-retryable rejection, or exhausted retries. Callers fold it into the
// chunk report's UploadFailed/UploadError fields so the run summary and the
// finalize-only report's errorSummary carry the real upload failure instead
// of a false 'Completed' rollup.
func (c *Collector) uploadChunkResult(
	ctx context.Context,
	opts *ChunkRunOptions,
	chunk Chunk,
	expectedChunks int,
	syftVersion, defenderStatus string,
	startedAt, completedAt time.Time,
	tmpPath string,
	report chunkReport,
	onFrame func(streamType, line string),
) error {
	endpoint := fmt.Sprintf("%s/api/v1/agents/%s/sbom/chunks",
		strings.TrimRight(c.APIBaseURL, "/"),
		url.PathEscape(c.NodeID))

	sampleWarnings := report.SampleWarnings
	if sampleWarnings == nil {
		sampleWarnings = []string{}
	}
	dynamicExcludes := report.DynamicExcludes
	if dynamicExcludes == nil {
		dynamicExcludes = []string{}
	}

	// SBOM bytes (optional part; REQUIRED by the contract when Completed).
	var sbomBytes []byte
	if tmpPath != "" {
		data, readErr := os.ReadFile(tmpPath)
		if readErr == nil {
			sbomBytes = data
		} else {
			onFrame("stderr", fmt.Sprintf("[SBOM] [chunk %s] could not read SBOM temp file for upload: %v", chunk.ID, readErr))
		}
	}

	metadata := chunkMetadata{
		RunID:                   opts.RunID,
		ChunkID:                 chunk.ID,
		RootPath:                chunk.Root,
		Status:                  report.Status,
		StartedAt:               startedAt.Format(time.RFC3339),
		CompletedAt:             completedAt.Format(time.RFC3339),
		DurationMs:              completedAt.Sub(startedAt).Milliseconds(),
		CompressedBytes:         int64(len(sbomBytes)),
		UncompressedBytes:       report.UncompressedBytes,
		ComponentCount:          0,
		SkippedPathsCount:       report.SkippedPathsCount,
		WarningCount:            report.WarningCount,
		SampleWarnings:          sampleWarnings,
		ErrorSummary:            errSummaryFor(report),
		SyftVersion:             syftVersion,
		DynamicExcludes:         dynamicExcludes,
		DefenderExclusionStatus: defenderStatus,
		// Finalize is ALWAYS false on chunk uploads: a concurrent worker pool
		// completes chunks out of plan order, so no chunk may trigger the
		// server-side merge. The post-drain finalize-only report does.
		Finalize:       false,
		ExpectedChunks: expectedChunks,
	}
	if report.Status == ChunkStatusCompleted && len(sbomBytes) > 0 {
		metadata.ComponentCount = countCycloneDXComponentsFromGzip(sbomBytes)
	}

	body, contentType, err := buildChunkMultipartBody(metadata, sbomBytes)
	if err != nil {
		onFrame("stderr", fmt.Sprintf("[SBOM] [chunk %s] failed to build chunk upload: %v", chunk.ID, err))
		return fmt.Errorf("failed to build chunk upload: %w", err)
	}

	client := c.httpClient()
	maxAttempts := c.maxUploadAttempts()

	// Chunk metadata MUST reach the backend even when the run was cancelled
	// mid-flight (the backend converges the run from the chunk reports), so
	// both the per-attempt contexts AND the retry backoff pace off a detached
	// parent (WithoutCancel). The old code slept the backoff on the already-
	// cancelled per-attempt context, so retries never waited; WithoutCancel's
	// Done() is nil, so the backoff always elapses while run-level
	// cancellation can never shorten it.
	retryCtx := context.WithoutCancel(ctx)
	cancelNoted := false

	for attempt := 1; attempt <= maxAttempts; attempt++ {
		attemptCtx, cancelAttempt := context.WithTimeout(retryCtx, c.uploadTimeout())
		req, reqErr := http.NewRequestWithContext(attemptCtx, http.MethodPost, endpoint, strings.NewReader(body))
		if reqErr != nil {
			cancelAttempt()
			onFrame("stderr", fmt.Sprintf("[SBOM] [chunk %s] failed to build chunk upload request: %v", chunk.ID, reqErr))
			return fmt.Errorf("failed to build chunk upload request: %w", reqErr)
		}
		req.ContentLength = int64(len(body))
		req.GetBody = func() (io.ReadCloser, error) {
			return io.NopCloser(strings.NewReader(body)), nil
		}
		req.Header.Set("Authorization", "Bearer "+c.Token)
		req.Header.Set("Content-Type", contentType)

		resp, err := client.Do(req)
		if err != nil {
			cancelAttempt()
			if attempt < maxAttempts {
				noteRunCancellationOnce(ctx, chunk.ID, &cancelNoted, onFrame)
				c.waitBeforeRetryDetached(retryCtx, attempt, maxAttempts, err.Error(), onFrame)
				continue
			}
			onFrame("stderr", fmt.Sprintf("[SBOM] [chunk %s] chunk upload failed after %d attempts: %v", chunk.ID, maxAttempts, err))
			return fmt.Errorf("chunk upload failed after %d attempts: %w", maxAttempts, err)
		}

		respBody, _ := io.ReadAll(io.LimitReader(resp.Body, 64*1024))
		status := resp.StatusCode
		_ = resp.Body.Close()
		cancelAttempt()

		if status == http.StatusOK || status == http.StatusAccepted || status == http.StatusCreated {
			onFrame("stdout", fmt.Sprintf("[SBOM] [chunk %s] uploaded (%s, %d compressed bytes)", chunk.ID, report.Status, len(sbomBytes)))
			return nil
		}

		lastErr := fmt.Errorf("API returned HTTP %d: %s", status, strings.TrimSpace(string(respBody)))
		if !isRetryableStatus(status) {
			onFrame("stderr", fmt.Sprintf("[SBOM] [chunk %s] chunk upload rejected: %v", chunk.ID, lastErr))
			return fmt.Errorf("chunk upload rejected: %w", lastErr)
		}
		if attempt < maxAttempts {
			noteRunCancellationOnce(ctx, chunk.ID, &cancelNoted, onFrame)
			c.waitBeforeRetryDetached(retryCtx, attempt, maxAttempts, lastErr.Error(), onFrame)
			continue
		}
		onFrame("stderr", fmt.Sprintf("[SBOM] [chunk %s] chunk upload failed after %d attempts: %v", chunk.ID, maxAttempts, lastErr))
		return fmt.Errorf("chunk upload failed after %d attempts: %w", maxAttempts, lastErr)
	}

	// Unreachable (the loop always returns within maxAttempts >= 1), but keep
	// the compiler happy.
	return fmt.Errorf("chunk upload delivery failed")
}

// uploadFinalizeReport sends the SINGLE finalize-only report for a chunked
// run: a multipart/form-data POST to the same /sbom/chunks endpoint carrying
// ONLY the plain 'metadata' form field (finalizeMetadata: finalize=true,
// expectedChunks, optional errorSummary — no chunkId, no sbom part). The
// backend treats it as a pure merge/rollup trigger for the run.
//
// Protocol (review fix): chunk uploads never carry finalize=true — a
// concurrent worker pool completes chunks out of plan order, so tagging the
// last-planned chunk could merge before slower siblings persist their
// payloads. The runner calls this AFTER the pool drains (every chunk scanned
// AND its upload attempted), so the merge only runs once every chunk payload
// is persisted. The report is sent even when chunks failed/timed out (that is
// when the server needs the rollup) and even when zero chunks uploaded
// successfully (the server then marks the run Failed).
//
// Cancellation gate: when the RUN context was cancelled (operator
// CANCEL_COMMAND) the report is NOT sent — the dispatcher/reaper converge the
// run instead.
//
// Retries use the same bounded pattern as chunk uploads, with the backoff
// paced off a detached parent (context.WithoutCancel) so a cancelled
// per-attempt context can never disable the backoff.
// finalizeReportResult is the outcome of one finalize-only report delivery.
type finalizeReportResult struct {
	// Sent is true when the report reached the server (HTTP 2xx).
	Sent bool
	// OverallStatus is the server's run rollup from the response body
	// ('Completed' | 'Partial' | 'Failed'); empty when the body could not be
	// parsed or the report was never delivered.
	OverallStatus string
	// Merged is true when the server actually stored the merged SBOM.
	Merged bool
	// Err is non-nil when delivery failed (transport error, non-2xx after
	// retries, or encode/build failure). A nil Err with Sent=true means the
	// server accepted and processed the report.
	Err error
}

func (c *Collector) uploadFinalizeReport(
	ctx context.Context,
	opts *ChunkRunOptions,
	expectedChunks int,
	errorSummary string,
	onFrame func(streamType, line string),
) finalizeReportResult {
	// Cancellation gate: on operator cancel the dispatcher/reaper converges
	// the run; sending a finalize report would race that convergence. NOT an
	// error — the run was cancelled deliberately.
	if ctx.Err() != nil {
		onFrame("stdout", "[SBOM] Run cancelled; finalize report skipped (dispatcher/reaper will converge the run)")
		return finalizeReportResult{}
	}

	endpoint := fmt.Sprintf("%s/api/v1/agents/%s/sbom/chunks",
		strings.TrimRight(c.APIBaseURL, "/"),
		url.PathEscape(c.NodeID))

	metadataJSON, err := json.Marshal(finalizeMetadata{
		RunID:          opts.RunID,
		Finalize:       true,
		ExpectedChunks: expectedChunks,
		ErrorSummary:   errorSummary,
	})
	if err != nil {
		msg := fmt.Sprintf("finalize report: failed to encode metadata: %v", err)
		onFrame("stderr", "[SBOM] "+msg)
		return finalizeReportResult{Err: errors.New(msg)}
	}
	body, contentType, err := buildMultipartFromJSON(metadataJSON, nil)
	if err != nil {
		msg := fmt.Sprintf("finalize report: failed to build upload: %v", err)
		onFrame("stderr", "[SBOM] "+msg)
		return finalizeReportResult{Err: errors.New(msg)}
	}

	client := c.httpClient()
	maxAttempts := c.maxUploadAttempts()

	// Same detached-retry pattern as chunk uploads: the backoff paces off a
	// WithoutCancel parent (Done() is nil, so it always elapses) and each
	// attempt gets its own fresh timeout context.
	retryCtx := context.WithoutCancel(ctx)

	for attempt := 1; attempt <= maxAttempts; attempt++ {
		attemptCtx, cancelAttempt := context.WithTimeout(retryCtx, c.uploadTimeout())
		req, reqErr := http.NewRequestWithContext(attemptCtx, http.MethodPost, endpoint, strings.NewReader(body))
		if reqErr != nil {
			cancelAttempt()
			msg := fmt.Sprintf("finalize report: failed to build upload request: %v", reqErr)
			onFrame("stderr", "[SBOM] "+msg)
			return finalizeReportResult{Err: errors.New(msg)}
		}
		req.ContentLength = int64(len(body))
		req.GetBody = func() (io.ReadCloser, error) {
			return io.NopCloser(strings.NewReader(body)), nil
		}
		req.Header.Set("Authorization", "Bearer "+c.Token)
		req.Header.Set("Content-Type", contentType)

		resp, err := client.Do(req)
		if err != nil {
			cancelAttempt()
			if attempt < maxAttempts {
				c.waitBeforeRetryDetached(retryCtx, attempt, maxAttempts, err.Error(), onFrame)
				continue
			}
			msg := fmt.Sprintf("finalize report failed after %d attempts: %v", maxAttempts, err)
			onFrame("stderr", "[SBOM] "+msg)
			return finalizeReportResult{Err: errors.New(msg)}
		}

		respBody, _ := io.ReadAll(io.LimitReader(resp.Body, 64*1024))
		status := resp.StatusCode
		_ = resp.Body.Close()
		cancelAttempt()

		if status == http.StatusOK || status == http.StatusAccepted || status == http.StatusCreated {
			// Parse the server's rollup from the response body so the command
			// result reflects the SERVER's verdict, not just delivery success.
			result := parseFinalizeReportResponse(respBody)
			result.Sent = true
			onFrame("stdout", fmt.Sprintf(
				"[SBOM] Finalize report uploaded; server merge triggered (overall=%s merged=%s)",
				orUnknown(result.OverallStatus), boolWord(result.Merged)))
			return result
		}

		lastErr := fmt.Errorf("API returned HTTP %d: %s", status, strings.TrimSpace(string(respBody)))
		if !isRetryableStatus(status) {
			msg := fmt.Sprintf("finalize report rejected: %v", lastErr)
			onFrame("stderr", "[SBOM] "+msg)
			return finalizeReportResult{Err: errors.New(msg)}
		}
		if attempt < maxAttempts {
			c.waitBeforeRetryDetached(retryCtx, attempt, maxAttempts, lastErr.Error(), onFrame)
			continue
		}
		msg := fmt.Sprintf("finalize report failed after %d attempts: %v", maxAttempts, lastErr)
		onFrame("stderr", "[SBOM] "+msg)
		return finalizeReportResult{Err: errors.New(msg)}
	}

	// Unreachable (the loop always returns), but keep the compiler happy.
	return finalizeReportResult{Err: errors.New("finalize report delivery failed")}
}

// finalizeReportResponse mirrors SbomChunkUploadAcceptedResponse (the fields
// this runner cares about). Unknown/extra fields are ignored.
type finalizeReportResponse struct {
	OverallStatus string `json:"overallStatus"`
	Merged        bool   `json:"merged"`
}

// parseFinalizeReportResponse extracts the server's rollup verdict from the
// finalize-only report's response body. A malformed/empty body yields empty
// fields (delivery still counts as Sent) — the server's persisted status is
// authoritative either way.
func parseFinalizeReportResponse(body []byte) finalizeReportResult {
	if len(body) == 0 {
		return finalizeReportResult{}
	}

	var parsed finalizeReportResponse
	if err := json.Unmarshal(body, &parsed); err != nil {
		return finalizeReportResult{}
	}

	return finalizeReportResult{OverallStatus: parsed.OverallStatus, Merged: parsed.Merged}
}

func orUnknown(status string) string {
	if status == "" {
		return "unknown"
	}

	return status
}

func boolWord(b bool) string {
	if b {
		return "true"
	}

	return "false"
}

// runErrorSummary builds the bounded errorSummary for the finalize-only
// report: empty when every chunk succeeded, otherwise a short run-level
// summary (e.g. "2/3 chunks failed (1 timed out)"). Chunk-upload failures are
// counted and their first error appended, so the server receives the real
// HTTP/transport failure instead of falling back to a generic rollup message.
func runErrorSummary(summary *ChunkRunSummary) string {
	if summary == nil || summary.Overall == ChunkStatusCompleted {
		return ""
	}
	notSucceeded := summary.TotalChunks - summary.SucceededChunks
	summaryText := fmt.Sprintf("%d/%d chunks failed", notSucceeded, summary.TotalChunks)
	var details []string
	if summary.TimedOutChunks > 0 {
		details = append(details, fmt.Sprintf("%d timed out", summary.TimedOutChunks))
	}
	if summary.FailedChunks > 0 {
		details = append(details, fmt.Sprintf("%d failed", summary.FailedChunks))
	}
	if summary.SkippedChunks > 0 {
		details = append(details, fmt.Sprintf("%d skipped", summary.SkippedChunks))
	}
	if summary.UploadFailedChunks > 0 {
		details = append(details, fmt.Sprintf("%d upload failed", summary.UploadFailedChunks))
	}
	if len(details) > 0 {
		summaryText += " (" + strings.Join(details, ", ") + ")"
	}
	if summary.LastUploadError != "" {
		summaryText += ": " + summary.LastUploadError
	}
	return truncateForError(summaryText, maxChunkErrorSummaryLen)
}

// noteRunCancellationOnce re-checks the run context between upload attempts
// and reports (once) that retries continue detached: the run was cancelled,
// but the chunk metadata still needs to reach the backend so the server can
// converge the run from the chunk reports.
func noteRunCancellationOnce(ctx context.Context, chunkID string, noted *bool, onFrame func(streamType, line string)) {
	if *noted || ctx.Err() == nil {
		return
	}
	*noted = true
	onFrame("stdout", fmt.Sprintf("[SBOM] [chunk %s] run cancelled; completing chunk metadata upload detached", chunkID))
}

// errSummaryFor folds a chunk report's error (plus pre-flight/stderr warning
// context carried on the report) into the bounded errorSummary metadata field.
func errSummaryFor(report chunkReport) string {
	if report.Err == nil {
		return ""
	}
	return truncateForError(report.Err.Error(), maxChunkErrorSummaryLen)
}

// waitBeforeRetryDetached sleeps for the attempt's backoff on the DETACHED
// retry context (context.WithoutCancel of the run context). The backoff
// ALWAYS elapses: the caller must never pass the already-cancelled per-
// attempt context here (that made every retry fire instantly), and run-level
// cancellation cannot shorten the wait — chunk metadata retries are
// deliberately detached so the backend always receives the chunk report.
func (c *Collector) waitBeforeRetryDetached(
	retryCtx context.Context,
	attempt, maxAttempts int,
	reason string,
	onFrame func(streamType, line string),
) {
	backoff := retryBackoffs[min(attempt-1, len(retryBackoffs)-1)]
	onFrame("stdout", fmt.Sprintf("[SBOM] Chunk upload attempt %d/%d failed (%s); retrying in %s...",
		attempt, maxAttempts, reason, backoff))

	timer := time.NewTimer(backoff)
	defer timer.Stop()
	select {
	case <-retryCtx.Done(): // WithoutCancel: Done() is nil; never fires.
	case <-timer.C:
	}
}

// runTier1Inventory runs the Tier 1 fast OS inventory collection and upload
// alongside a chunked SBOM run (best-effort: failures are frames, never fatal
// to the SBOM run). Shared with the on-demand 'collect_inventory' command via
// RunTier1Inventory.
func (c *Collector) runTier1Inventory(ctx context.Context, onFrame func(streamType, line string)) {
	RunTier1Inventory(ctx, c.APIBaseURL, c.NodeID, c.Token, c.Insecure, onFrame)
}

// RunTier1Inventory collects the Tier 1 fast OS inventory and uploads it to
// POST {apiBaseURL}/api/v1/agents/{nodeID}/inventory (gzipped JSON, bounded
// retries). It never panics; errors are returned for the caller to frame.
func RunTier1Inventory(
	ctx context.Context,
	apiBaseURL, nodeID, token string,
	insecure bool,
	onFrame func(streamType, line string),
) error {
	if onFrame == nil {
		onFrame = func(string, string) {}
	}

	snapshot, err := packages.CollectOsInventory(ctx)
	if err != nil {
		return fmt.Errorf("Tier 1 inventory collection failed: %w", err)
	}
	onFrame("stdout", fmt.Sprintf("[Inventory] Collected %d package(s) from %s",
		len(snapshot.Packages), strings.Join(snapshot.Sources, ", ")))

	client := newDefaultClient(insecure, packages.DefaultInventoryUploadTimeout)
	if err := packages.UploadInventory(ctx, client, apiBaseURL, nodeID, token, snapshot,
		packages.DefaultInventoryUploadTimeout, packages.DefaultInventoryUploadAttempts, onFrame); err != nil {
		return err
	}
	onFrame("stdout", fmt.Sprintf("[Inventory] Uploaded %d package(s)", len(snapshot.Packages)))
	return nil
}

// buildChunkMultipartBody assembles the multipart/form-data body: part
// 'metadata' (JSON) always, part 'sbom' (gzipped CycloneDX) when bytes exist.
func buildChunkMultipartBody(metadata chunkMetadata, sbomBytes []byte) (string, string, error) {
	metadataJSON, err := json.Marshal(metadata)
	if err != nil {
		return "", "", fmt.Errorf("failed to encode chunk metadata: %w", err)
	}
	return buildMultipartFromJSON(metadataJSON, sbomBytes)
}

// buildMultipartFromJSON assembles a multipart/form-data body from an
// already-encoded metadata payload: part 'metadata' (JSON) always, part 'sbom'
// (gzipped CycloneDX) when bytes exist.
//
// Wire contract: 'metadata' is a plain form FIELD (Content-Disposition WITHOUT
// a filename) because the backend reads it via form["metadata"]; a
// filename-bearing part would land in ASP.NET Core's form.Files instead and
// every chunk upload would 400. The optional 'sbom' part stays a FILE part
// (the backend reads it via form.Files["sbom"]). The finalize-only report
// (uploadFinalizeReport) reuses this builder with nil sbom bytes, so its body
// carries ONLY the 'metadata' field part.
func buildMultipartFromJSON(metadataJSON, sbomBytes []byte) (string, string, error) {
	var buf strings.Builder
	writer := multipart.NewWriter(&buf)

	metadataPart, err := writer.CreateFormField("metadata")
	if err != nil {
		return "", "", fmt.Errorf("failed to create metadata part: %w", err)
	}
	if _, err := metadataPart.Write(metadataJSON); err != nil {
		return "", "", fmt.Errorf("failed to write metadata part: %w", err)
	}

	if len(sbomBytes) > 0 {
		sbomHeader := textproto.MIMEHeader{}
		sbomHeader.Set("Content-Disposition", `form-data; name="sbom"; filename="sbom.cdx.json.gz"`)
		sbomHeader.Set("Content-Type", "application/gzip")
		sbomPart, err := writer.CreatePart(sbomHeader)
		if err != nil {
			return "", "", fmt.Errorf("failed to create sbom part: %w", err)
		}
		if _, err := sbomPart.Write(sbomBytes); err != nil {
			return "", "", fmt.Errorf("failed to write sbom part: %w", err)
		}
	}

	if err := writer.Close(); err != nil {
		return "", "", fmt.Errorf("failed to finalize multipart body: %w", err)
	}
	return buf.String(), writer.FormDataContentType(), nil
}

// countCycloneDXComponentsFromGzip counts the components array in a gzipped
// CycloneDX document (streaming token walk; returns 0 on any parse failure —
// component count is diagnostic metadata, never a scan outcome).
func countCycloneDXComponentsFromGzip(gzipped []byte) int {
	reader, err := gzip.NewReader(strings.NewReader(string(gzipped)))
	if err != nil {
		return 0
	}
	defer reader.Close()
	return countCycloneDXComponents(bufio.NewReader(reader))
}

// countCycloneDXComponents walks a JSON token stream counting the entries of
// the top-level "components" array (0 when absent or malformed). Components
// are objects, so each '{'...'}' element at array depth counts once.
func countCycloneDXComponents(r io.Reader) int {
	decoder := json.NewDecoder(r)

	// Depth convention (matches encoding/json's Token stream): the top-level
	// '{' opens at depth 0 -> values inside it sit at depth 1; the components
	// array's '[' opens at depth 1 -> element containers sit at depth 2 and
	// their closing '}' is seen while depth is still 2 (it decrements to 1).
	depth := 0
	inComponents := false // the "components" key was seen; its '[' is next
	arrayOpen := false    // inside the components array
	elementOpen := false  // inside one component element container
	count := 0

	for {
		token, err := decoder.Token()
		if err != nil {
			return count
		}

		delim, isDelim := token.(json.Delim)
		if !isDelim {
			// The "components" key at the document top level (depth 1).
			if !arrayOpen && depth == 1 {
				if key, ok := token.(string); ok && key == "components" {
					inComponents = true
				}
			}
			continue
		}

		switch delim {
		case '{', '[':
			if inComponents && !arrayOpen {
				// The '[' immediately after the "components" key.
				arrayOpen = true
				inComponents = false
			} else if arrayOpen && !elementOpen && depth == 2 {
				// Opening '{' of a component element (elements sit at depth 2).
				elementOpen = true
			}
			depth++
		case '}', ']':
			depth--
			if arrayOpen && elementOpen && depth == 2 {
				// Closing '}' of a component element.
				count++
				elementOpen = false
			}
			if arrayOpen && depth == 1 {
				// Closing ']' of the components array.
				arrayOpen = false
			}
		}
	}
}

// mergeWarningSamples folds pre-flight and stderr warning samples into the
// bounded (<=20) unique sample list for chunk metadata.
func mergeWarningSamples(preflightSamples, stderrSamples []string) []string {
	seen := make(map[string]struct{})
	var merged []string
	for _, sample := range append(append([]string{}, preflightSamples...), stderrSamples...) {
		sample = strings.TrimSpace(sample)
		if sample == "" {
			continue
		}
		if _, dup := seen[sample]; dup {
			continue
		}
		seen[sample] = struct{}{}
		merged = append(merged, truncateSample(sample))
		if len(merged) >= maxSyftWarningSamples {
			break
		}
	}
	sort.Strings(merged)
	return merged
}
