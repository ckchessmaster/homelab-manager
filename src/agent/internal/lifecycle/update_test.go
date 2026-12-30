package lifecycle

import (
	"context"
	"errors"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestCompareSemver(t *testing.T) {
	tests := []struct {
		a, b string
		want int
		ok   bool
	}{
		{"1.17.11", "1.13.1", 1, true},
		{"1.13.1", "1.17.11", -1, true},
		{"v1.17.11", "1.17.11", 0, true},
		{"1.17.15-rc.1", "1.17.15", -1, true},
		{"1.17.15-alpha.2", "1.17.15-alpha.10", -1, true},
		{"1.17.15+build.1", "1.17.15+build.2", 0, true},
		{"dev", "1.17.15", 0, false},
		{"", "1.17.15", 0, false},
		// 4th segment (revision) must participate in ordering, not be discarded.
		{"1.2.3.1", "1.2.3.2", -1, true},
		{"1.2.3.2", "1.2.3.1", 1, true},
		{"1.2.3.10", "1.2.3.9", 1, true},
		{"1.2.3", "1.2.3.0", 0, true},
		{"1.2.3.1", "1.2.3", 1, true},
		{"1.2.3.1-rc.1", "1.2.3.2", -1, true},
		{"1.2.3.x", "1.2.3.1", 0, false},
	}

	for _, tc := range tests {
		got, ok := compareSemver(tc.a, tc.b)
		if ok != tc.ok || got != tc.want {
			t.Errorf("compareSemver(%q, %q) = (%d, %v), want (%d, %v)", tc.a, tc.b, got, ok, tc.want, tc.ok)
		}
	}
}

func TestReplaceExecutable(t *testing.T) {
	tempDir := t.TempDir()

	srcPath := filepath.Join(tempDir, "agent.tmp")
	dstPath := filepath.Join(tempDir, "agent")

	if err := os.WriteFile(srcPath, []byte("new-version-binary"), 0755); err != nil {
		t.Fatalf("failed to create src file: %v", err)
	}

	if err := os.WriteFile(dstPath, []byte("old-version-binary"), 0755); err != nil {
		t.Fatalf("failed to create dst file: %v", err)
	}

	if err := replaceExecutable(srcPath, dstPath); err != nil {
		t.Fatalf("replaceExecutable failed: %v", err)
	}

	content, err := os.ReadFile(dstPath)
	if err != nil {
		t.Fatalf("failed to read dst: %v", err)
	}

	if string(content) != "new-version-binary" {
		t.Fatalf("expected 'new-version-binary', got '%s'", string(content))
	}
}

func TestFailUpdate(t *testing.T) {
	var capturedMsg interface{}
	writeJSON := func(v interface{}) error {
		capturedMsg = v
		return nil
	}

	testErr := errors.New("binary verification failed")
	err := failUpdate(writeJSON, "node-1", "job-1", "1.1.0", testErr)

	if !errors.Is(err, testErr) {
		t.Fatalf("expected %v, got %v", testErr, err)
	}

	appliedMsg, ok := capturedMsg.(UpdateAppliedMessage)
	if !ok {
		t.Fatalf("expected UpdateAppliedMessage, got %T", capturedMsg)
	}

	if appliedMsg.Success {
		t.Fatalf("expected Success=false, got true")
	}

	if appliedMsg.Error != "binary verification failed" {
		t.Fatalf("expected error string 'binary verification failed', got '%s'", appliedMsg.Error)
	}
}

func TestPerformSelfUpdate_BlocksDowngradeAndEqualVersion(t *testing.T) {
	cases := []struct {
		name    string
		current string
		target  string
	}{
		{"downgrade", "1.17.11", "1.13.1"},
		{"equal", "1.17.11", "v1.17.11"},
		{"4th-segment downgrade", "1.17.11.2", "1.17.11.1"},
	}

	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			var applied *UpdateAppliedMessage
			writeJSON := func(v interface{}) error {
				if msg, ok := v.(UpdateAppliedMessage); ok {
					applied = &msg
				}
				return nil
			}

			err := PerformSelfUpdate(
				context.Background(),
				"job-1",
				"node-1",
				"http://127.0.0.1:1/should-not-be-called",
				tc.target,
				tc.current,
				"tok",
				false,
				writeJSON,
			)
			if err == nil {
				t.Fatalf("expected error for %s -> %s", tc.current, tc.target)
			}
			if !strings.Contains(err.Error(), "refusing to downgrade") {
				t.Fatalf("unexpected error: %v", err)
			}
			if applied == nil || applied.Success {
				t.Fatalf("expected UPDATE_APPLIED with success=false, got %+v", applied)
			}
		})
	}
}