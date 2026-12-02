//go:build linux

package metrics

import (
	"os"
	"path/filepath"
	"testing"
)

func TestReadLinuxBootID_Fallbacks(t *testing.T) {
	dir := t.TempDir()

	bootIDFile := filepath.Join(dir, "boot_id")
	procStatFile := filepath.Join(dir, "stat")

	if err := os.WriteFile(bootIDFile, []byte("550e8400-e29b-41d4-a716-446655440000\n"), 0o600); err != nil {
		t.Fatal(err)
	}
	if err := os.WriteFile(procStatFile, []byte("cpu 1 2 3 4\nbtime 1700000000\n"), 0o600); err != nil {
		t.Fatal(err)
	}

	if got := readLinuxBootID(bootIDFile, procStatFile); got != "550e8400-e29b-41d4-a716-446655440000" {
		t.Fatalf("expected boot_id file value, got %q", got)
	}

	// Missing boot_id -> falls back to btime-<val> from /proc/stat
	if got := readLinuxBootID(filepath.Join(dir, "missing"), procStatFile); got != "btime-1700000000" {
		t.Fatalf("expected btime fallback 'btime-1700000000', got %q", got)
	}
}
