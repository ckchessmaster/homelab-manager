package sbom

import (
	"fmt"
	"strings"
	"testing"
)

// TestComputePreflightExcludesReparsePoints verifies NTFS reparse points and
// junctions become chunk-root-relative subtree excludes.
func TestComputePreflightExcludesReparsePoints(t *testing.T) {
	entries := []preflightEntry{
		{RelPath: "System.sav", Attributes: FileAttributeReparsePoint},
		{RelPath: `Users\chris\AppData\Local\Temp`, Attributes: FileAttributeReparsePoint},
		{RelPath: "normal-file.txt", Attributes: 0x20}, // plain file: kept
	}

	result := computePreflightExcludes(entries)
	if result.SkippedPathsCount != 2 {
		t.Errorf("expected 2 skipped paths, got %d (%+v)", result.SkippedPathsCount, result)
	}
	joined := strings.Join(result.Excludes, "\n")
	if !strings.Contains(joined, "./System.sav/**") {
		t.Errorf("expected './System.sav/**' exclude, got %v", result.Excludes)
	}
	if !strings.Contains(joined, "./Users/chris/AppData/Local/Temp/**") {
		t.Errorf("expected backslash path normalized to forward slashes, got %v", result.Excludes)
	}
	if strings.Contains(joined, "normal-file.txt") {
		t.Errorf("plain files must not be excluded, got %v", result.Excludes)
	}
	if len(result.Warnings) == 0 {
		t.Error("expected warning samples for the excluded paths")
	}
}

// TestComputePreflightExcludesBrokenSymlinks verifies broken/unreadable
// readlinks (e.g. .antigravitycli) are excluded and counted.
func TestComputePreflightExcludesBrokenSymlinks(t *testing.T) {
	entries := []preflightEntry{
		{RelPath: ".antigravitycli", IsSymlink: true, ReadlinkErr: true},
		{RelPath: "good-link", IsSymlink: true}, // readable symlink: kept
	}

	result := computePreflightExcludes(entries)
	if result.SkippedPathsCount != 1 {
		t.Errorf("expected 1 skipped path, got %d", result.SkippedPathsCount)
	}
	joined := strings.Join(result.Excludes, "\n")
	if !strings.Contains(joined, "./.antigravitycli/**") {
		t.Errorf("expected broken symlink excluded, got %v", result.Excludes)
	}
	if strings.Contains(joined, "good-link") {
		t.Errorf("readable symlinks must not be pre-flight excluded, got %v", result.Excludes)
	}
}

// TestComputePreflightExcludesCloudPlaceholders verifies OneDrive/Cloud Files
// placeholders (offline/recall attributes and the cloud reparse tag range)
// are excluded so syft never hydrates them during indexing.
func TestComputePreflightExcludesCloudPlaceholders(t *testing.T) {
	entries := []preflightEntry{
		{RelPath: "OneDrive/file.txt", Attributes: FileAttributeOffline},
		{RelPath: "Cloud/doc.txt", Attributes: FileAttributeRecallOnOpen},
		{RelPath: "Recall/data.bin", Attributes: FileAttributeRecallOnDataAccess},
		{RelPath: "CloudTag/x.txt", ReparseTag: 0x9000001A},
		{RelPath: "CloudTagHigh/y.txt", ReparseTag: 0x9000601A},
		{RelPath: "Local/z.txt", Attributes: 0x20, ReparseTag: 0x90000019}, // below range: kept
	}

	result := computePreflightExcludes(entries)
	if result.SkippedPathsCount != 5 {
		t.Errorf("expected 5 cloud placeholders excluded, got %d (%v)", result.SkippedPathsCount, result.Excludes)
	}
	joined := strings.Join(result.Excludes, "\n")
	if strings.Contains(joined, "./Local/z.txt") {
		t.Errorf("reparse tag below the cloud range must not be excluded, got %v", result.Excludes)
	}
}

// TestComputePreflightExcludesUnreadable verifies stat-denied entries are
// excluded without aborting the scan.
func TestComputePreflightExcludesUnreadable(t *testing.T) {
	entries := []preflightEntry{
		{RelPath: "locked-dir", StatErr: true},
	}
	result := computePreflightExcludes(entries)
	if result.SkippedPathsCount != 1 {
		t.Errorf("expected 1 skipped path, got %d (%v)", result.SkippedPathsCount, result.Excludes)
	}
	joined := strings.Join(result.Excludes, "\n")
	if !strings.Contains(joined, "./locked-dir/**") {
		t.Errorf("expected unreadable entry excluded, got %v", result.Excludes)
	}
}

func TestComputePreflightExcludesCap(t *testing.T) {
	// Exclude cap: only maxPreflightExcludes excludes are emitted, with an
	// explicit capped warning.
	entries := make([]preflightEntry, 0, maxPreflightExcludes+50)
	for i := 0; i < maxPreflightExcludes+50; i++ {
		entries = append(entries, preflightEntry{
			RelPath:    fmt.Sprintf("dir-%04d", i),
			Attributes: FileAttributeReparsePoint,
		})
	}

	result := computePreflightExcludes(entries)
	if len(result.Excludes) != maxPreflightExcludes {
		t.Errorf("expected excludes capped at %d, got %d", maxPreflightExcludes, len(result.Excludes))
	}
	if !result.Capped {
		t.Error("expected Capped=true when the exclude budget is exhausted")
	}
	joined := strings.Join(result.Warnings, "\n")
	if !strings.Contains(joined, "cap reached") {
		t.Errorf("expected an explicit capped warning, got %v", result.Warnings)
	}
}

// TestComputePreflightExcludesEntryCap verifies the scanned-entry budget is
// enforced with an explicit warning.
func TestComputePreflightExcludesEntryCap(t *testing.T) {
	entries := make([]preflightEntry, 0, maxPreflightEntries+10)
	for i := 0; i < maxPreflightEntries+10; i++ {
		entries = append(entries, preflightEntry{RelPath: fmt.Sprintf("f-%06d", i)})
	}
	// Make the last in-budget entry a reparse point so we can prove scanning
	// stopped at the cap.
	entries[maxPreflightEntries-1].Attributes = FileAttributeReparsePoint

	result := computePreflightExcludes(entries)
	if !result.Capped {
		t.Error("expected Capped=true when the entry budget is exhausted")
	}
	if len(result.Excludes) != 1 {
		t.Errorf("expected exactly the one in-budget reparse point excluded, got %v", result.Excludes)
	}
	joined := strings.Join(result.Warnings, "\n")
	if !strings.Contains(joined, "scan cap reached") {
		t.Errorf("expected an explicit scan-cap warning, got %v", result.Warnings)
	}
}

// TestComputePreflightExcludesSampleBound verifies warning samples stay
// bounded at 20 unique truncated strings.
func TestComputePreflightExcludesSampleBound(t *testing.T) {
	entries := make([]preflightEntry, 0, 100)
	for i := 0; i < 100; i++ {
		entries = append(entries, preflightEntry{
			RelPath:    fmt.Sprintf("very/long/path/segment-%03d/subdir/file.dat", i),
			Attributes: FileAttributeReparsePoint,
		})
	}

	result := computePreflightExcludes(entries)
	if len(result.Warnings) > maxPreflightSamples {
		t.Errorf("expected at most %d warning samples, got %d", maxPreflightSamples, len(result.Warnings))
	}
	for _, sample := range result.Warnings {
		if len(sample) > maxPreflightSampleLen {
			t.Errorf("warning sample exceeds truncation bound: %q", sample)
		}
	}
}

// TestIsCloudPlaceholder verifies the cloud reparse tag range boundaries.
func TestIsCloudPlaceholder(t *testing.T) {
	if !IsCloudPlaceholder(0x9000001A) {
		t.Error("expected the cloud range minimum to be a placeholder")
	}
	if !IsCloudPlaceholder(0x9000601A) {
		t.Error("expected the cloud range maximum to be a placeholder")
	}
	if IsCloudPlaceholder(0x90000019) {
		t.Error("expected the tag below the range to not be a placeholder")
	}
	if IsCloudPlaceholder(0x9000601B) {
		t.Error("expected the tag above the range to not be a placeholder")
	}
	if IsCloudPlaceholder(0) {
		t.Error("expected tag 0 (not a reparse point) to not be a placeholder")
	}
}

// TestChunkRelativeMSYSNormalization verifies MSYS/Git-Bash style paths
// ('/c/System.sav') canonicalize to Windows drive paths for chunk-root
// matching. (The walker itself is Windows-only; this exercises the pure
// normalization the walker relies on.)
func TestChunkRelativeMSYSNormalization(t *testing.T) {
	normalized := NormalizeWindowsPath("/c/System.sav")
	if normalized != "C:/System.sav" {
		t.Errorf("expected MSYS path normalized to 'C:/System.sav', got %q", normalized)
	}

	// The chunk-relative comparison the walker performs:
	root := NormalizeWindowsPath(`C:\`)
	if root != "C:/" {
		t.Errorf("expected drive root 'C:/', got %q", root)
	}
	if !strings.HasPrefix(strings.ToLower(NormalizeWindowsPath(`/c/System.sav`)), strings.ToLower(root)) {
		t.Error("expected the MSYS path to fall under the C:\\ chunk root after normalization")
	}
}

// TestPreflightWalkErrorSkipDir verifies the WalkDir errored-entry
// classification the Windows pre-flight walker relies on: only an errored
// DIRECTORY may SkipDir; an errored FILE / reparse point must let the walk
// continue (SkipDir from a non-directory aborts the entire parent directory).
func TestPreflightWalkErrorSkipDir(t *testing.T) {
	if !preflightWalkErrorSkipDir(true) {
		t.Error("an errored directory must SkipDir (do not descend)")
	}
	if preflightWalkErrorSkipDir(false) {
		t.Error("an errored file/reparse point must NOT SkipDir (record the skip and continue)")
	}
}

// TestChunkRelativeFromNormalized verifies the pure chunk-root-relative trim:
// the prefix match is CASE-INSENSITIVE (Windows) but the trim happens by
// matched length on the ORIGINAL string, so the relative path preserves the
// walked path's casing instead of coming back mangled (or as a full path).
func TestChunkRelativeFromNormalized(t *testing.T) {
	tests := []struct {
		name    string
		root    string
		path    string
		wantRel string
		wantOK  bool
	}{
		{
			name:    "case-insensitive prefix trim preserves original casing",
			root:    "C:/Program Files",
			path:    "c:/program files/app/file.txt",
			wantRel: "app/file.txt",
			wantOK:  true,
		},
		{
			name:    "exact casing still works",
			root:    "C:/Program Files",
			path:    "C:/Program Files (x86)/app/file.txt",
			wantRel: "",
			wantOK:  false, // 'C:/Program Files (x86)' is NOT under 'C:/Program Files'
		},
		{
			name:    "mixed casing under root",
			root:    "C:/Program Files",
			path:    "C:/PROGRAM FILES/Sub/DEEP/file.exe",
			wantRel: "Sub/DEEP/file.exe",
			wantOK:  true,
		},
		{
			name:    "drive root chunk",
			root:    "C:/",
			path:    "c:/users/alice",
			wantRel: "users/alice",
			wantOK:  true,
		},
		{
			name:    "path equals root",
			root:    "C:/Users",
			path:    "c:/users",
			wantRel: "",
			wantOK:  false,
		},
		{
			name:    "path outside root",
			root:    "C:/Users",
			path:    "D:/Other/file.txt",
			wantRel: "",
			wantOK:  false,
		},
		{
			name:    "sibling prefix is not a match",
			root:    "C:/Users",
			path:    "C:/UsersOther/file.txt",
			wantRel: "",
			wantOK:  false,
		},
		{
			name:    "empty root never matches",
			root:    "",
			path:    "C:/Users/alice",
			wantRel: "",
			wantOK:  false,
		},
		{
			name:    "MSYS-normalized path under drive-root chunk",
			root:    NormalizeWindowsPath(`C:\`),
			path:    NormalizeWindowsPath(`/c/System.sav`),
			wantRel: "System.sav",
			wantOK:  true,
		},
	}

	for _, tt := range tests {
		t.Run(tt.name, func(t *testing.T) {
			rel, ok := chunkRelativeFromNormalized(tt.root, tt.path)
			if ok != tt.wantOK || rel != tt.wantRel {
				t.Errorf("chunkRelativeFromNormalized(%q, %q) = (%q, %v), want (%q, %v)",
					tt.root, tt.path, rel, ok, tt.wantRel, tt.wantOK)
			}
		})
	}
}
