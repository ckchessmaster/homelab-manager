package sbom

import (
	"fmt"
	"strings"
)

// Per-chunk-root pre-flight safety scanner.
//
// Before syft is invoked on a chunk root, the agent walks the root (bounded)
// and collects paths syft must NOT index: NTFS reparse points/junction loops,
// broken symlinks/unreadable readlinks, and OneDrive/Cloud Files placeholders
// (hydrating those files during indexing would trigger massive downloads).
// Each hit becomes a chunk-root-relative syft --exclude pattern.
//
// The detection logic below is PURE (injectable attribute snapshot entries)
// so it is unit-tested on every OS; the real filesystem walk lives in
// mounts_windows.go behind the windows build tag.

// Preflight scan bounds (spec contract): at most maxPreflightEntries scanned
// entries and maxPreflightExcludes emitted excludes per chunk; hitting either
// cap produces an explicit warning instead of silently truncating.
const (
	maxPreflightEntries  = 50_000
	maxPreflightExcludes = 500

	// maxPreflightSamples bounds the truncated warning samples carried per
	// chunk (mirrors the syft stderr warning sample cap).
	maxPreflightSamples = 20

	// maxPreflightSampleLen truncates individual warning samples.
	maxPreflightSampleLen = 200
)

// NTFS file attribute flags (winnt.h). FILE_ATTRIBUTE_REPARSE_POINT marks
// junctions/mount points/symlinks; the OFFLINE/RECALL_* flags mark
// cloud-files placeholders whose content is NOT on disk yet.
const (
	FileAttributeReparsePoint       uint32 = 0x400
	FileAttributeOffline            uint32 = 0x1000
	FileAttributeRecallOnOpen       uint32 = 0x200000
	FileAttributeRecallOnDataAccess uint32 = 0x400000
)

// Cloud Files reparse tag range: IO_REPARSE_TAG_CLOUD (0x9000001A) through
// the provider-specific cloud tags. Files carrying these tags are OneDrive/
// DropBox/etc. placeholders and must never be hydrated during indexing.
const (
	cloudFilesReparseTagMin = 0x9000001A
	cloudFilesReparseTagMax = 0x9000601A
)

// preflightEntry is one scanned path's attribute snapshot. RelPath is
// slash-separated and relative to the chunk root ('Users\\chris\\file' ->
// 'Users/chris/file'). The flags/errors are filled by the platform walker
// (or synthesized in tests).
type preflightEntry struct {
	RelPath     string
	Attributes  uint32
	ReparseTag  uint32 // 0 when not a reparse point
	IsSymlink   bool   // lstat reports a symlink
	ReadlinkErr bool   // symlink target unreadable/broken (e.g. .antigravitycli)
	StatErr     bool   // entry metadata unreadable (ACL denied)
}

// preflightResult is the outcome of one bounded pre-flight scan.
type preflightResult struct {
	// Excludes are chunk-root-relative syft --exclude patterns.
	Excludes []string
	// SkippedPathsCount counts every path excluded (broken links, reparse
	// points, cloud placeholders, unreadable entries).
	SkippedPathsCount int
	// Warnings are up to maxPreflightSamples unique truncated sample strings.
	Warnings []string
	// Capped is true when the entry or exclude budget was exhausted; an
	// explicit warning is appended in that case.
	Capped bool
}

// IsCloudPlaceholder reports whether a reparse tag falls in the Cloud Files
// provider range (OneDrive and friends).
func IsCloudPlaceholder(reparseTag uint32) bool {
	return reparseTag >= cloudFilesReparseTagMin && reparseTag <= cloudFilesReparseTagMax
}

// IsCloudAttributePlaceholder reports whether file attributes mark a cloud
// placeholder whose data is not resident (offline or recall-on-open/access).
func IsCloudAttributePlaceholder(attributes uint32) bool {
	return attributes&(FileAttributeOffline|FileAttributeRecallOnOpen|FileAttributeRecallOnDataAccess) != 0
}

// computePreflightExcludes converts attribute snapshots into chunk-root-
// relative exclude patterns. Pure and bounded: entries past
// maxPreflightEntries are not scanned, excludes past maxPreflightExcludes are
// dropped, and both conditions append an explicit capped warning.
func computePreflightExcludes(entries []preflightEntry) preflightResult {
	var result preflightResult
	seen := make(map[string]struct{}, len(entries))
	cappedWarned := false

	emit := func(relPath, reason string) {
		if result.SkippedPathsCount >= maxPreflightExcludes {
			if !cappedWarned {
				cappedWarned = true
				result.Capped = true
				result.Warnings = append(result.Warnings, truncateSample(
					fmt.Sprintf("pre-flight exclude cap reached (%d excludes); remaining unsafe paths are NOT excluded", maxPreflightExcludes)))
			}
			return
		}
		if _, dup := seen[relPath]; dup {
			return
		}
		seen[relPath] = struct{}{}

		// Unsafe entries are directories or directory-like reparse points:
		// exclude the whole subtree (a junction loop or cloud placeholder
		// folder can contain thousands of unsafe descendants).
		pattern := "./" + relPath + "/**"
		result.Excludes = append(result.Excludes, pattern)
		result.SkippedPathsCount++

		if len(result.Warnings) < maxPreflightSamples {
			result.Warnings = append(result.Warnings, truncateSample(
				fmt.Sprintf("pre-flight excluded %s (%s)", relPath, reason)))
		}
	}

	scanned := 0
	for _, entry := range entries {
		if scanned >= maxPreflightEntries {
			result.Capped = true
			result.Warnings = append(result.Warnings, truncateSample(
				fmt.Sprintf("pre-flight scan cap reached (%d entries); the chunk root may contain unscanned unsafe paths", maxPreflightEntries)))
			break
		}
		scanned++

		relPath := strings.ReplaceAll(strings.TrimSpace(entry.RelPath), `\`, `/`)
		if relPath == "" || relPath == "." {
			continue
		}

		switch {
		case entry.StatErr:
			emit(relPath, "unreadable entry")
		case entry.IsSymlink && entry.ReadlinkErr:
			emit(relPath, "broken or unreadable symlink")
		case entry.Attributes&FileAttributeReparsePoint != 0:
			emit(relPath, "NTFS reparse point/junction")
		case IsCloudPlaceholder(entry.ReparseTag):
			emit(relPath, "cloud files placeholder (reparse tag)")
		case IsCloudAttributePlaceholder(entry.Attributes):
			emit(relPath, "cloud files placeholder (offline/recall attribute)")
		}
	}

	return result
}

// truncateSample bounds a warning sample string.
func truncateSample(s string) string {
	if len(s) <= maxPreflightSampleLen {
		return s
	}
	return s[:maxPreflightSampleLen]
}
