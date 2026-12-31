package sbom

import (
	"reflect"
	"strings"
	"testing"
)

// TestWindowsBaselinePreserved42 guards the exclude parity contract: the
// baseline windowsExcludes list in collector.go must stay at exactly 42
// entries (the C# SbomDefaultExcludes parity test binds against this list),
// and every entry must remain a valid syft resolver pattern.
func TestWindowsBaselinePreserved42(t *testing.T) {
	if len(windowsExcludes) != 42 {
		t.Fatalf("expected exactly 42 baseline windowsExcludes entries, got %d (parity with SbomDefaultExcludes.cs broken)", len(windowsExcludes))
	}
	for _, pattern := range windowsExcludes {
		if _, err := ValidateExcludePattern(pattern); err != nil {
			t.Errorf("baseline windowsExcludes entry %q is no longer syft-resolver valid: %v", pattern, err)
		}
	}
	if len(unixExcludes) == 0 {
		t.Fatal("expected unixExcludes to be populated")
	}
}

// TestTranslateExcludesForChunkUsersRoot covers the canonical translation:
// scanning C:\Users re-roots './Users/All Users/**' to './All Users/**' and
// drops patterns scoped to other subtrees ('./Windows/**').
func TestTranslateExcludesForChunkUsersRoot(t *testing.T) {
	got := TranslateExcludesForChunk(windowsExcludes, "Users")

	joined := strings.Join(got, "\n")

	// Re-rooted patterns:
	if !strings.Contains(joined, "./All Users/**") {
		t.Errorf("expected './Users/All Users/**' re-rooted to './All Users/**', got:\n%s", joined)
	}
	if !strings.Contains(joined, "./Default User/**") {
		t.Errorf("expected './Users/Default User/**' re-rooted to './Default User/**', got:\n%s", joined)
	}

	// Dropped patterns (different subtree):
	for _, dropped := range []string{
		"./Windows/**",
		"./Users/All Users/**", // original form must be gone
		"./Program Files/WindowsApps/**",
		"./ProgramData/Docker/**",
	} {
		if strings.Contains(joined, dropped) {
			t.Errorf("expected %q to be dropped for the Users chunk, got:\n%s", dropped, joined)
		}
	}

	// Position-independent globs are kept verbatim:
	for _, kept := range []string{
		"**/node_modules/**",
		"**/AppData/Roaming/**",
		"**/*.iso",
	} {
		if !strings.Contains(joined, kept) {
			t.Errorf("expected %q kept verbatim for the Users chunk", kept)
		}
	}
}

// TestTranslateExcludesForChunkProgramFiles covers the Program Files chunk:
// './Program Files/WindowsApps/**' re-roots to './WindowsApps/**' and
// unrelated top-level patterns are dropped.
func TestTranslateExcludesForChunkProgramFiles(t *testing.T) {
	got := TranslateExcludesForChunk(windowsExcludes, "Program Files")
	joined := strings.Join(got, "\n")

	if !strings.Contains(joined, "./WindowsApps/**") {
		t.Errorf("expected './Program Files/WindowsApps/**' re-rooted to './WindowsApps/**', got:\n%s", joined)
	}
	if strings.Contains(joined, "./Windows/**") {
		t.Errorf("expected './Windows/**' dropped for the Program Files chunk")
	}
	if !strings.Contains(joined, "**/node_modules/**") {
		t.Errorf("expected '**/node_modules/**' kept for the Program Files chunk")
	}
}

// TestTranslateExcludesForChunkRootScope verifies the scope-root chunk
// (rootRel == '') keeps every baseline pattern verbatim.
func TestTranslateExcludesForChunkRootScope(t *testing.T) {
	got := TranslateExcludesForChunk(windowsExcludes, "")
	if !reflect.DeepEqual(got, windowsExcludes) {
		t.Errorf("scope-root translation must preserve the baseline verbatim:\n got: %v\nwant: %v", got, windowsExcludes)
	}
}

// TestTranslateExcludesForChunkLinuxVar covers the Linux /var chunk:
// './var/lib/docker/**' re-roots to './lib/docker/**' and root patterns for
// other trees are dropped.
func TestTranslateExcludesForChunkLinuxVar(t *testing.T) {
	got := TranslateExcludesForChunk(unixExcludes, "var")
	joined := strings.Join(got, "\n")

	if !strings.Contains(joined, "./lib/docker/**") {
		t.Errorf("expected './var/lib/docker/**' re-rooted to './lib/docker/**', got:\n%s", joined)
	}
	if !strings.Contains(joined, "./lib/kubelet/**") {
		t.Errorf("expected './var/lib/kubelet/**' re-rooted to './lib/kubelet/**', got:\n%s", joined)
	}
	if strings.Contains(joined, "./proc/**") {
		t.Errorf("expected './proc/**' dropped for the /var chunk")
	}
	if !strings.Contains(joined, "**/.cache/**") {
		t.Errorf("expected '**/.cache/**' kept for the /var chunk")
	}
}

// TestTranslateExcludesForChunkLinuxUsr verifies the /usr chunk drops every
// './...' pattern (none of the unix baseline lives under /usr) while keeping
// the '**/' globs.
func TestTranslateExcludesForChunkLinuxUsr(t *testing.T) {
	got := TranslateExcludesForChunk(unixExcludes, "usr")
	for _, pattern := range got {
		if strings.HasPrefix(pattern, "./") {
			t.Errorf("expected no './...' patterns for the /usr chunk, got %q", pattern)
		}
	}
	joined := strings.Join(got, "\n")
	if !strings.Contains(joined, "**/.cache/**") {
		t.Errorf("expected '**/.cache/**' kept for the /usr chunk")
	}
}

// TestTranslateExcludesForChunkRootExclusion verifies a pattern that would
// exclude the chunk root itself is dropped (the planner never plans such a
// root, and keeping it would produce an empty scan), while patterns under the
// chunk root are re-rooted.
func TestTranslateExcludesForChunkRootExclusion(t *testing.T) {
	baseline := []string{"./opt/**", "./opt/sub/**", "**/x/**"}
	got := TranslateExcludesForChunk(baseline, "opt")
	if !reflect.DeepEqual(got, []string{"./sub/**", "**/x/**"}) {
		t.Errorf("expected root-excluding pattern dropped and subtree re-rooted, got %v", got)
	}
}

// TestNormalizeWindowsPath covers MSYS/Git-Bash normalization and cleaning.
func TestNormalizeWindowsPath(t *testing.T) {
	tests := []struct{ input, expected string }{
		{"/c/System.sav", "C:/System.sav"},
		{"/C/Users", "C:/Users"},
		{`C:\Users\chris`, "C:/Users/chris"},
		{`c:\`, "C:/"},
		{"C:\\Users\\..\\Windows", "C:/Windows"},
		{"  /d/Data  ", "D:/Data"},
		{"", ""},
		// MSYS-style single-letter paths are drive paths, not root-relative:
		{"/a/b/../c", "A:/c"},
	}
	for _, tt := range tests {
		if got := NormalizeWindowsPath(tt.input); got != tt.expected {
			t.Errorf("NormalizeWindowsPath(%q) = %q, want %q", tt.input, got, tt.expected)
		}
	}
}

// TestChunkRootRelativity verifies absolute chunk roots convert to the
// chunk-root-relative form the translation expects.
func TestChunkRootRelativity(t *testing.T) {
	tests := []struct {
		root     string
		goos     string
		expected string
	}{
		{`C:\Users`, "windows", "Users"},
		{`C:\Program Files`, "windows", "Program Files"},
		{`C:\`, "windows", ""},
		{`D:\Data`, "windows", "Data"},
		{`/usr`, "linux", "usr"},
		{`/`, "linux", ""},
		{`/var/lib`, "linux", "var/lib"},
	}
	for _, tt := range tests {
		if got := ChunkRootRelativity(tt.root, tt.goos); got != tt.expected {
			t.Errorf("ChunkRootRelativity(%q, %q) = %q, want %q", tt.root, tt.goos, got, tt.expected)
		}
	}
}

// TestTranslateExcludesPerUserChunk verifies per-user chunks (rootRel
// 'Users/chris') drop the whole-users baseline patterns and keep globs.
func TestTranslateExcludesPerUserChunk(t *testing.T) {
	got := TranslateExcludesForChunk(windowsExcludes, "Users/chris")
	joined := strings.Join(got, "\n")

	if strings.Contains(joined, "./All Users/**") {
		t.Errorf("expected './All Users/**' dropped for the per-user chunk")
	}
	if strings.Contains(joined, "./Windows/**") {
		t.Errorf("expected './Windows/**' dropped for the per-user chunk")
	}
	if !strings.Contains(joined, "**/AppData/Local/Temp/**") {
		t.Errorf("expected '**/AppData/Local/Temp/**' kept for the per-user chunk")
	}
}