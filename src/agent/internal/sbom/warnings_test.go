package sbom

import (
	"strings"
	"testing"
)

// TestParseSyftWarningsAccessDenied covers the core contract: syft stderr
// permission-denial lines ('Access is denied') are counted as warnings and
// skipped paths WITHOUT aborting the chunk.
func TestParseSyftWarningsAccessDenied(t *testing.T) {
	stderr := strings.Join([]string{
		`2026-12-31T12:00:01Z WARN unable to access path=C:\Users\chris\.config: Access is denied.`,
		`2026-12-31T12:00:02Z WARN unable to access path=C:\Users\chris\.ssh: Access is denied.`,
		`2026-12-31T12:00:03Z INFO scanned 100 files`,
		``,
	}, "\n")

	stats := parseSyftWarnings(stderr)
	if stats.WarningCount != 2 {
		t.Errorf("expected 2 warning lines, got %d", stats.WarningCount)
	}
	if stats.SkippedPathsCount != 2 {
		t.Errorf("expected 2 skipped paths, got %d", stats.SkippedPathsCount)
	}
	if len(stats.Samples) != 2 {
		t.Errorf("expected 2 samples, got %d: %v", len(stats.Samples), stats.Samples)
	}
	joined := strings.Join(stats.Samples, "\n")
	if !strings.Contains(joined, ".config") || !strings.Contains(joined, ".ssh") {
		t.Errorf("expected both denied paths sampled, got %v", stats.Samples)
	}
}

// TestParseSyftWarningsBrokenReadlink verifies broken readlink / symlink
// errors are captured as skipped paths.
func TestParseSyftWarningsBrokenReadlink(t *testing.T) {
	stderr := "WARN unable to readlink C:\\Users\\chris\\broken-link: The system cannot find the path specified.\n"
	stats := parseSyftWarnings(stderr)
	if stats.WarningCount != 1 || stats.SkippedPathsCount != 1 {
		t.Errorf("expected 1 warning + 1 skipped path, got %+v", stats)
	}
}

// TestParseSyftWarningsSampleBound verifies at most 20 unique truncated
// samples are retained.
func TestParseSyftWarningsSampleBound(t *testing.T) {
	var lines []string
	for i := 0; i < 100; i++ {
		lines = append(lines, "WARN unable to access path=C:\\deeply\\nested\\directory\\structure\\file-"+strings.Repeat("x", i%50)+".dat: Access is denied.")
	}
	stats := parseSyftWarnings(strings.Join(lines, "\n"))

	if stats.WarningCount != 100 {
		t.Errorf("expected all 100 warning lines counted, got %d", stats.WarningCount)
	}
	if len(stats.Samples) > maxSyftWarningSamples {
		t.Errorf("expected at most %d samples, got %d", maxSyftWarningSamples, len(stats.Samples))
	}
	for _, sample := range stats.Samples {
		if len(sample) > maxSyftWarningSampleLen {
			t.Errorf("sample exceeds truncation bound: %q", sample)
		}
	}
}

// TestParseSyftWarningsIgnoresNoise verifies non-warning progress lines are
// not counted.
func TestParseSyftWarningsIgnoresNoise(t *testing.T) {
	stderr := strings.Join([]string{
		"INFO[0001] scanning directory",
		"INFO[0002] cataloging 500 packages",
		"",
	}, "\n")

	stats := parseSyftWarnings(stderr)
	if stats.WarningCount != 0 || stats.SkippedPathsCount != 0 {
		t.Errorf("expected no warnings for pure progress output, got %+v", stats)
	}
}

// TestParseSyftWarningsEmpty verifies empty stderr yields zero stats.
func TestParseSyftWarningsEmpty(t *testing.T) {
	stats := parseSyftWarnings("")
	if stats.WarningCount != 0 || stats.SkippedPathsCount != 0 || len(stats.Samples) != 0 {
		t.Errorf("expected empty stats, got %+v", stats)
	}
}

// TestParseSyftWarningsDuplicateSamples verifies duplicate warning lines
// collapse to one unique sample while still counting each occurrence.
func TestParseSyftWarningsDuplicateSamples(t *testing.T) {
	line := "WARN unable to access path=C:\\locked: Access is denied."
	stats := parseSyftWarnings(strings.Repeat(line+"\n", 5))
	if stats.WarningCount != 5 {
		t.Errorf("expected 5 counted warnings, got %d", stats.WarningCount)
	}
	if len(stats.Samples) != 1 {
		t.Errorf("expected 1 unique sample, got %d: %v", len(stats.Samples), stats.Samples)
	}
}
