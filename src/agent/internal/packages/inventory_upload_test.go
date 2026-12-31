package packages

import (
	"compress/gzip"
	"context"
	"encoding/json"
	"io"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync"
	"testing"
	"time"
)

// TestUploadInventoryRequestContract verifies the Tier 1 inventory upload wire
// contract: the raw gzipped snapshot JSON is POSTed to
// /api/v1/agents/{nodeId}/inventory with the node Bearer token and
// application/gzip content type (the same auth pattern as the SBOM upload).
func TestUploadInventoryRequestContract(t *testing.T) {
	var mu sync.Mutex
	var gotPath, gotAuth, gotContentType string
	var gotBody []byte
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		body, _ := io.ReadAll(r.Body)
		mu.Lock()
		gotPath = r.URL.Path
		gotAuth = r.Header.Get("Authorization")
		gotContentType = r.Header.Get("Content-Type")
		gotBody = body
		mu.Unlock()
		w.WriteHeader(http.StatusOK)
	}))
	defer server.Close()

	snapshot := &OsInventorySnapshot{
		CollectedAt: time.Now().UTC().Truncate(time.Second),
		OsDistro:    "alpine",
		OsVersion:   "3.20.3",
		Sources:     []string{"apk"},
		Packages: []InstalledPackage{
			{Name: "musl", Version: "1.2.4_r2", Source: "apk"},
		},
	}

	// Trailing slash on the base URL must not produce a double slash.
	err := UploadInventory(context.Background(), nil, server.URL+"/", "node-123", "tok-abc", snapshot,
		5*time.Second, 1, nil)
	if err != nil {
		t.Fatalf("UploadInventory failed: %v", err)
	}

	mu.Lock()
	defer mu.Unlock()
	if gotPath != "/api/v1/agents/node-123/inventory" {
		t.Errorf("unexpected upload path: %q", gotPath)
	}
	if gotAuth != "Bearer tok-abc" {
		t.Errorf("unexpected auth header: %q", gotAuth)
	}
	if gotContentType != "application/gzip" {
		t.Errorf("unexpected content type: %q", gotContentType)
	}

	// The body is the gzipped snapshot JSON.
	zr, err := gzip.NewReader(strings.NewReader(string(gotBody)))
	if err != nil {
		t.Fatalf("upload body is not gzip: %v", err)
	}
	raw, err := io.ReadAll(zr)
	if err != nil {
		t.Fatalf("gzip read failed: %v", err)
	}
	var decoded OsInventorySnapshot
	if err := json.Unmarshal(raw, &decoded); err != nil {
		t.Fatalf("decoded body is not the snapshot JSON: %v", err)
	}
	if len(decoded.Packages) != 1 || decoded.Packages[0].Name != "musl" || decoded.Packages[0].Version != "1.2.4_r2" {
		t.Errorf("unexpected decoded packages: %+v", decoded.Packages)
	}
	if decoded.OsDistro != "alpine" || decoded.OsVersion != "3.20.3" {
		t.Errorf("unexpected decoded os metadata: %+v", decoded)
	}
}

// TestUploadInventoryNonRetryableStatus verifies a deterministic client error
// (401) fails fast: exactly one attempt, no retry backoff.
func TestUploadInventoryNonRetryableStatus(t *testing.T) {
	origBackoffs := inventoryRetryBackoffs
	inventoryRetryBackoffs = []time.Duration{time.Millisecond, time.Millisecond}
	t.Cleanup(func() { inventoryRetryBackoffs = origBackoffs })

	var mu sync.Mutex
	attempts := 0
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		mu.Lock()
		attempts++
		mu.Unlock()
		w.WriteHeader(http.StatusUnauthorized)
	}))
	defer server.Close()

	err := UploadInventory(context.Background(), nil, server.URL, "node-1", "tok", &OsInventorySnapshot{},
		5*time.Second, 3, nil)
	if err == nil {
		t.Fatal("expected an error for 401")
	}
	mu.Lock()
	got := attempts
	mu.Unlock()
	if got != 1 {
		t.Errorf("expected exactly 1 attempt (401 is non-retryable), got %d", got)
	}
}

// TestUploadInventoryRetriesTransientStatus verifies retryable statuses
// (503) are retried up to the attempt budget and the backoffs elapse between
// attempts (the budget is consumed even though every attempt fails).
func TestUploadInventoryRetriesTransientStatus(t *testing.T) {
	origBackoffs := inventoryRetryBackoffs
	inventoryRetryBackoffs = []time.Duration{20 * time.Millisecond, 20 * time.Millisecond}
	t.Cleanup(func() { inventoryRetryBackoffs = origBackoffs })

	var mu sync.Mutex
	attempts := 0
	start := time.Now()
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		mu.Lock()
		attempts++
		mu.Unlock()
		w.WriteHeader(http.StatusServiceUnavailable)
	}))
	defer server.Close()

	err := UploadInventory(context.Background(), nil, server.URL, "node-1", "tok", &OsInventorySnapshot{},
		5*time.Second, 3, nil)
	if err == nil {
		t.Fatal("expected an error after exhausting retries")
	}
	elapsed := time.Since(start)
	mu.Lock()
	got := attempts
	mu.Unlock()
	if got != 3 {
		t.Errorf("expected 3 attempts (initial + 2 retries), got %d", got)
	}
	if elapsed < 30*time.Millisecond {
		t.Errorf("retry backoffs did not elapse: total elapsed %v", elapsed)
	}
}
