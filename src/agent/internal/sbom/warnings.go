package sbom

import (
	"sort"
	"strings"
)

// syft stderr warning capture.
//
// syft reports per-path indexing problems on stderr ('WARN unable to access
// path=...', 'Access is denied', broken readlink errors). Those lines are
// EXPECTED on real hosts and must never abort a chunk: they are parsed into
// warningCount / skippedPathsCount plus up to 20 unique truncated sample
// strings carried in the chunk metadata.

// maxSyftWarningSamples bounds the unique truncated warning samples reported
// per chunk (metadata contract).
const maxSyftWarningSamples = 20

// maxSyftWarningSampleLen truncates individual warning samples.
const maxSyftWarningSampleLen = 200

// syftWarningNeedlePairs map stderr substrings to (isSkippedPath). A matching
// line counts toward warningCount always; lines that name an inaccessible
// path also count toward skippedPathsCount.
var syftWarningNeedlePairs = []struct {
	needle        string
	isSkippedPath bool
}{
	{"access is denied", true},
	{"WARN unable to access path=", true},
	{"unable to access path=", true},
	{"permission denied", true},
	{"readlink", true},
	{"broken symlink", true},
	{"no such file or directory", true},
	{"the system cannot find the path", true},
	{"WARN", false},
	{"warning", false},
}

// syftWarningStats is the parsed outcome of one syft stderr capture.
type syftWarningStats struct {
	// WarningCount is the total number of warning lines seen.
	WarningCount int
	// SkippedPathsCount is the number of warning lines naming an inaccessible
	// path (syft skipped indexing that path but continued).
	SkippedPathsCount int
	// Samples are up to maxSyftWarningSamples unique truncated warning lines.
	Samples []string
}

// parseSyftWarnings parses syft stderr text into warning statistics. Pure
// function (unit-tested on every OS): permission-denial and broken-link lines
// are counted and sampled; generic progress lines are ignored.
func parseSyftWarnings(stderrText string) syftWarningStats {
	var stats syftWarningStats
	seenSamples := make(map[string]struct{})

	for _, line := range strings.Split(stderrText, "\n") {
		line = strings.TrimSpace(strings.TrimSuffix(line, "\r"))
		if line == "" {
			continue
		}
		if !isSyftWarningLine(line) {
			continue
		}

		stats.WarningCount++
		if isSyftSkippedPathLine(line) {
			stats.SkippedPathsCount++
		}

		if len(stats.Samples) < maxSyftWarningSamples {
			sample := truncateSample(line)
			if _, dup := seenSamples[sample]; !dup {
				seenSamples[sample] = struct{}{}
				stats.Samples = append(stats.Samples, sample)
			}
		}
	}

	// Deterministic sample order: sorted (the contract allows any order, but
	// stable output keeps chunk metadata diffs clean).
	sort.Strings(stats.Samples)
	return stats
}

// isSyftWarningLine reports whether a stderr line is a syft warning/error
// worth counting (any known needle, case-insensitive).
func isSyftWarningLine(line string) bool {
	lower := strings.ToLower(line)
	for _, pair := range syftWarningNeedlePairs {
		if strings.Contains(lower, strings.ToLower(pair.needle)) {
			return true
		}
	}
	return false
}

// isSyftSkippedPathLine reports whether a warning line names a specific path
// syft could not index (counts toward skippedPathsCount).
func isSyftSkippedPathLine(line string) bool {
	lower := strings.ToLower(line)
	for _, pair := range syftWarningNeedlePairs {
		if pair.isSkippedPath && strings.Contains(lower, strings.ToLower(pair.needle)) {
			return true
		}
	}
	return false
}
