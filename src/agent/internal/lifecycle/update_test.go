package lifecycle

import (
	"context"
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
	}

	for _, tc := range tests {
		got, ok := compareSemver(tc.a, tc.b)
		if ok != tc.ok || got != tc.want {
			t.Errorf("compareSemver(%q, %q) = (%d, %v), want (%d, %v)", tc.a, tc.b, got, ok, tc.want, tc.ok)
		}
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
