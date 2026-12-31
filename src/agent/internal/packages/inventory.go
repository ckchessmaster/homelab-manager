package packages

import (
	"bufio"
	"bytes"
	"compress/gzip"
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"strings"
	"time"
)

// Tier 1 fast OS inventory: a lightweight, agentless snapshot of installed
// software that complements (never replaces) the Tier 2 syft SBOM scan. It is
// collected on startup, on a cadence (--inventory-interval, default 6h), and
// on demand via the 'collect_inventory' agent command, then uploaded as
// gzipped JSON to POST {apiBaseURL}/api/v1/agents/{nodeId}/inventory with the
// same node token used for the WebSocket hub.
//
// The inventory is NEVER folded into the 10s heartbeat: the heartbeat carries
// only pending-update summaries (bounded by maxSecurityPackages), while the
// full package list travels over its own outbound HTTP POST.

// InstalledPackage is one entry of the fast OS inventory.
type InstalledPackage struct {
	Name         string `json:"name"`
	Version      string `json:"version"`
	Publisher    string `json:"publisher,omitempty"`
	Architecture string `json:"architecture,omitempty"`
	Source       string `json:"source"`
	InstallDate  string `json:"installDate,omitempty"`
}

// OsInventorySnapshot is the Tier 1 inventory payload uploaded to the API.
type OsInventorySnapshot struct {
	CollectedAt time.Time          `json:"collectedAt"`
	OsDistro    string             `json:"osDistro"`
	OsVersion   string             `json:"osVersion"`
	OsCodename  string             `json:"osCodename"`
	Sources     []string           `json:"sources"`
	Packages    []InstalledPackage `json:"packages"`
	Warnings    []string           `json:"warnings,omitempty"`
}

// DefaultInventoryUploadAttempts bounds total inventory upload attempts
// (initial + retries), mirroring the SBOM uploader's retry budget.
const DefaultInventoryUploadAttempts = 3

// inventoryRetryBackoffs are the inter-attempt upload delays (indexed by
// attempt-1, clamped to the last entry). Package-level so unit tests can
// shrink them.
var inventoryRetryBackoffs = []time.Duration{1 * time.Second, 3 * time.Second}

// DefaultInventoryUploadTimeout bounds a SINGLE upload attempt.
const DefaultInventoryUploadTimeout = 60 * time.Second

// InventoryUploadIsRetryable reports whether an inventory upload HTTP status
// is a transient failure worth retrying (same classification as the SBOM
// uploader: gateway/timeout/rate-limit statuses are transient; deterministic
// client errors such as 400/401/403/404 are not).
func InventoryUploadIsRetryable(status int) bool {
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

// UploadInventory gzips the snapshot JSON and POSTs it to
// {apiBaseURL}/api/v1/agents/{nodeID}/inventory (Authorization: Bearer
// {token}, Content-Type: application/gzip) with bounded retries on transient
// transport errors and retryable HTTP statuses. client may be nil (a default
// client honoring the given timeout is created); onFrame may be nil.
func UploadInventory(
	ctx context.Context,
	client *http.Client,
	apiBaseURL string,
	nodeID string,
	token string,
	snapshot *OsInventorySnapshot,
	timeout time.Duration,
	maxAttempts int,
	onFrame func(streamType, line string),
) error {
	if snapshot == nil {
		return fmt.Errorf("inventory snapshot is nil")
	}
	if strings.TrimSpace(apiBaseURL) == "" {
		return fmt.Errorf("no API base URL configured for inventory upload")
	}
	if strings.TrimSpace(nodeID) == "" {
		return fmt.Errorf("no node id configured for inventory upload")
	}
	if timeout <= 0 {
		timeout = DefaultInventoryUploadTimeout
	}
	if maxAttempts <= 0 {
		maxAttempts = DefaultInventoryUploadAttempts
	}
	if client == nil {
		client = &http.Client{Timeout: timeout}
	}

	payload, err := jsonMarshalGzip(snapshot)
	if err != nil {
		return fmt.Errorf("failed to compress inventory payload: %w", err)
	}

	endpoint := fmt.Sprintf("%s/api/v1/agents/%s/inventory",
		strings.TrimRight(apiBaseURL, "/"),
		escapeURLPathSegment(nodeID))

	for attempt := 1; attempt <= maxAttempts; attempt++ {
		if err := ctx.Err(); err != nil {
			return err
		}

		attemptCtx, cancelAttempt := context.WithTimeout(ctx, timeout)
		req, err := http.NewRequestWithContext(attemptCtx, http.MethodPost, endpoint, bytes.NewReader(payload))
		if err != nil {
			cancelAttempt()
			return fmt.Errorf("failed to build inventory upload request: %w", err)
		}
		req.Header.Set("Authorization", "Bearer "+token)
		req.Header.Set("Content-Type", "application/gzip")

		resp, err := client.Do(req)
		if err != nil {
			cancelAttempt()
			if ctx.Err() != nil {
				return ctx.Err()
			}
			if attempt < maxAttempts {
				waitBeforeInventoryRetry(ctx, attempt, maxAttempts, err.Error(), onFrame)
				continue
			}
			return fmt.Errorf("inventory upload failed after %d attempts: %w", maxAttempts, err)
		}

		respBody, _ := io.ReadAll(io.LimitReader(resp.Body, 64*1024))
		status := resp.StatusCode
		_ = resp.Body.Close()
		cancelAttempt()

		if status == http.StatusOK || status == http.StatusAccepted || status == http.StatusCreated {
			return nil
		}

		lastErr := fmt.Errorf("API returned HTTP %d: %s", status, strings.TrimSpace(string(respBody)))
		if !InventoryUploadIsRetryable(status) {
			return lastErr
		}
		if attempt < maxAttempts {
			waitBeforeInventoryRetry(ctx, attempt, maxAttempts, lastErr.Error(), onFrame)
			continue
		}
		return fmt.Errorf("inventory upload failed after %d attempts: %w", maxAttempts, lastErr)
	}

	return fmt.Errorf("inventory upload failed after %d attempts", maxAttempts)
}

// jsonMarshalGzip returns the gzip-compressed JSON encoding of v.
func jsonMarshalGzip(v interface{}) ([]byte, error) {
	raw, err := json.Marshal(v)
	if err != nil {
		return nil, err
	}
	var buf bytes.Buffer
	gz := gzip.NewWriter(&buf)
	if _, err := gz.Write(raw); err != nil {
		return nil, err
	}
	if err := gz.Close(); err != nil {
		return nil, err
	}
	return buf.Bytes(), nil
}

// waitBeforeInventoryRetry emits a progress frame and sleeps for the attempt's
// backoff, aborting early on outer cancellation.
func waitBeforeInventoryRetry(
	ctx context.Context,
	attempt, maxAttempts int,
	reason string,
	onFrame func(streamType, line string),
) {
	backoff := inventoryRetryBackoffs[min(attempt-1, len(inventoryRetryBackoffs)-1)]
	if onFrame != nil {
		onFrame("stdout", fmt.Sprintf("[Inventory] Upload attempt %d/%d failed (%s); retrying in %s...",
			attempt, maxAttempts, reason, backoff))
	}
	timer := time.NewTimer(backoff)
	defer timer.Stop()
	select {
	case <-ctx.Done():
	case <-timer.C:
	}
}

// CollectOsInventory gathers the Tier 1 fast OS inventory for the current
// platform (Registry + winget on Windows, dpkg/rpm/apk on Linux, minimal
// snapshot elsewhere). Platform collection never fails the whole run: partial
// results carry warnings in the snapshot.
func CollectOsInventory(ctx context.Context) (*OsInventorySnapshot, error) {
	return collectOsInventory(ctx)
}

// escapeURLPathSegment minimally percent-encodes a path segment (node ids are
// GUIDs in managed deployments; the escape only guards against malformed ids).
func escapeURLPathSegment(segment string) string {
	var b strings.Builder
	for i := 0; i < len(segment); i++ {
		c := segment[i]
		if c <= 0x20 || c >= 0x7f || strings.IndexByte("/?#[]@:%", c) >= 0 {
			fmt.Fprintf(&b, "%%%02X", c)
		} else {
			b.WriteByte(c)
		}
	}
	return b.String()
}

// DedupeInstalledPackages removes duplicate packages keyed by
// (name, version), preserving first-seen order. Case-insensitive name match
// (Windows registry and winget report the same software with varying casing).
func DedupeInstalledPackages(packages []InstalledPackage) []InstalledPackage {
	if len(packages) == 0 {
		return nil
	}
	seen := make(map[string]struct{}, len(packages))
	out := make([]InstalledPackage, 0, len(packages))
	for _, p := range packages {
		key := strings.ToLower(strings.TrimSpace(p.Name)) + "\x00" + strings.TrimSpace(p.Version)
		if _, dup := seen[key]; dup {
			continue
		}
		seen[key] = struct{}{}
		out = append(out, p)
	}
	return out
}

// NormalizeInstallDate coerces the raw registry InstallDate value into a
// canonical YYYY-MM-DD string when it is an 8-digit yyyymmdd stamp; anything
// else is returned trimmed as-is (empty stays empty).
func NormalizeInstallDate(raw string) string {
	s := strings.TrimSpace(raw)
	if len(s) == 8 && isAllDigits(s) {
		return s[0:4] + "-" + s[4:6] + "-" + s[6:8]
	}
	return s
}

func isAllDigits(s string) bool {
	for i := 0; i < len(s); i++ {
		if s[i] < '0' || s[i] > '9' {
			return false
		}
	}
	return len(s) > 0
}

// ---------------------------------------------------------------------------
// Pure package-list parsers (unit-tested on every OS; no build tags)
// ---------------------------------------------------------------------------

// parseDpkgQueryOutput parses `dpkg-query -W -f='${Package}\t${Version}\t${Architecture}\t${Status}\n'`
// output, keeping only rows whose status is exactly 'install ok installed'.
func parseDpkgQueryOutput(output string) []InstalledPackage {
	var packages []InstalledPackage
	scanner := bufio.NewScanner(strings.NewReader(output))
	for scanner.Scan() {
		line := scanner.Text()
		if strings.TrimSpace(line) == "" {
			continue
		}
		fields := strings.Split(line, "\t")
		if len(fields) < 4 {
			continue
		}
		name := strings.TrimSpace(fields[0])
		version := strings.TrimSpace(fields[1])
		architecture := strings.TrimSpace(fields[2])
		status := strings.TrimSpace(fields[3])
		if name == "" || version == "" {
			continue
		}
		if status != "install ok installed" {
			continue
		}
		packages = append(packages, InstalledPackage{
			Name:         name,
			Version:      version,
			Architecture: architecture,
			Source:       "dpkg",
		})
	}
	return packages
}

// parseRpmQaOutput parses `rpm -qa --qf '%{NAME}\t%{VERSION}-%{RELEASE}\t%{ARCH}\t%{VENDOR}\n'`
// output (one installed package per tab-separated row).
func parseRpmQaOutput(output string) []InstalledPackage {
	var packages []InstalledPackage
	scanner := bufio.NewScanner(strings.NewReader(output))
	for scanner.Scan() {
		line := scanner.Text()
		if strings.TrimSpace(line) == "" {
			continue
		}
		fields := strings.Split(line, "\t")
		if len(fields) < 2 {
			continue
		}
		name := strings.TrimSpace(fields[0])
		if name == "" {
			continue
		}
		version := strings.TrimSpace(fields[1])
		architecture := ""
		publisher := ""
		if len(fields) > 2 {
			architecture = strings.TrimSpace(fields[2])
		}
		if len(fields) > 3 {
			publisher = strings.TrimSpace(fields[3])
		}
		packages = append(packages, InstalledPackage{
			Name:         name,
			Version:      version,
			Publisher:    publisher,
			Architecture: architecture,
			Source:       "rpm",
		})
	}
	return packages
}

// parseApkInfoOutput parses `apk info -v` output, where each line is a
// '<name>-<version>' token (e.g. 'musl-1.2.4-r2', 'py3-pip-24.0-r0'). The
// version is the trailing '-<digits...>' segment; names may themselves contain
// dashes, so the split happens at the LAST dash whose remainder starts with a
// digit. Lines without a parseable version are kept with an empty version.
func parseApkInfoOutput(output string) []InstalledPackage {
	var packages []InstalledPackage
	scanner := bufio.NewScanner(strings.NewReader(output))
	for scanner.Scan() {
		line := strings.TrimSpace(scanner.Text())
		if line == "" {
			continue
		}
		name, version := splitApkNameVersion(line)
		if name == "" {
			continue
		}
		packages = append(packages, InstalledPackage{
			Name:    name,
			Version: version,
			Source:  "apk",
		})
	}
	return packages
}

// splitApkNameVersion splits an apk 'name-version' token at the last dash
// whose remainder starts with a digit (apk versions always begin with a
// digit, package names may contain dashes).
func splitApkNameVersion(token string) (name, version string) {
	for i := len(token) - 1; i > 0; i-- {
		if token[i] == '-' && i+1 < len(token) && token[i+1] >= '0' && token[i+1] <= '9' {
			return token[:i], token[i+1:]
		}
	}
	return token, ""
}

// parseWingetListOutput parses `winget list --disable-interactivity
// --accept-source-agreements` output. The table has columns
// 'Name  Id  Version  Available  Source' separated by runs of 2+ spaces,
// preceded by a header line and a dashes separator. Rows with fewer columns
// than expected are parsed positionally best-effort (Name first, Version from
// the trailing columns, Source last).
func parseWingetListOutput(output string) []InstalledPackage {
	var packages []InstalledPackage
	scanner := bufio.NewScanner(strings.NewReader(output))
	for scanner.Scan() {
		line := scanner.Text()
		trimmed := strings.TrimSpace(line)
		if trimmed == "" {
			continue
		}
		// Header and dashes separator lines.
		if strings.HasPrefix(trimmed, "Name ") || strings.HasPrefix(trimmed, "Name\t") {
			continue
		}
		if isWingetDashesLine(trimmed) {
			continue
		}
		fields := splitWingetColumns(trimmed)
		if len(fields) == 0 {
			continue
		}
		name := fields[0]
		if name == "" {
			continue
		}
		version := ""
		source := ""
		switch {
		case len(fields) >= 5:
			// Name  Id  Version  Available  Source
			version = fields[2]
			source = fields[4]
		case len(fields) == 4:
			version = fields[2]
			source = fields[3]
		case len(fields) == 3:
			version = fields[1]
			source = fields[2]
		case len(fields) == 2:
			version = fields[1]
		}
		packages = append(packages, InstalledPackage{
			Name:    name,
			Version: version,
			Source:  defaultString(source, "winget"),
		})
	}
	return packages
}

// isWingetDashesLine reports whether a winget list line is the column
// separator (runs of dashes and spaces, optionally with '+' decorations).
func isWingetDashesLine(s string) bool {
	if s == "" {
		return false
	}
	sawDash := false
	for _, r := range s {
		switch r {
		case '-':
			sawDash = true
		case ' ', '+':
			// allowed between dash runs
		default:
			return false
		}
	}
	return sawDash
}

// splitWingetColumns splits a winget list row on runs of 2+ spaces (single
// spaces inside names/ids are preserved).
func splitWingetColumns(s string) []string {
	var fields []string
	for {
		start := strings.Index(s, "  ")
		if start < 0 {
			fields = append(fields, strings.TrimSpace(s))
			break
		}
		fields = append(fields, strings.TrimSpace(s[:start]))
		s = strings.TrimLeft(s[start:], " ")
	}
	return fields
}

func defaultString(value, fallback string) string {
	if strings.TrimSpace(value) == "" {
		return fallback
	}
	return value
}
