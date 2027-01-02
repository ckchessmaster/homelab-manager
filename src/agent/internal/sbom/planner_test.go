package sbom

import (
	"fmt"
	"reflect"
	"sort"
	"strings"
	"testing"
)

// fakeListing builds an injected ListDir from a map of directory -> entries.
// Unknown directories return an error (mirroring a missing/unreadable dir).
func fakeListing(entries map[string][]DirEntry) func(string) ([]DirEntry, error) {
	return func(dirPath string) ([]DirEntry, error) {
		list, ok := entries[dirPath]
		if !ok {
			return nil, fmt.Errorf("directory not found: %s", dirPath)
		}
		out := make([]DirEntry, len(list))
		copy(out, list)
		return out, nil
	}
}

func dir(name string) DirEntry {
	return DirEntry{Name: name, IsDir: true}
}

func symlink(name string) DirEntry {
	return DirEntry{Name: name, IsDir: true, IsSymlink: true}
}

func file(name string) DirEntry {
	return DirEntry{Name: name}
}

func chunkIDs(chunks []Chunk) []string {
	ids := make([]string, 0, len(chunks))
	for _, c := range chunks {
		ids = append(ids, c.ID)
	}
	return ids
}

// TestPlanWindowsSystemDriveChunks covers the deterministic Windows system-
// drive plan: the four canonical chunks, stable slug ids for other top-level
// directories, excluded baseline roots skipped, symlinks/junctions skipped,
// and files ignored.
func TestPlanWindowsSystemDriveChunks(t *testing.T) {
	listing := fakeListing(map[string][]DirEntry{
		`C:\`: {
			dir("Program Files"),
			dir("Program Files (x86)"),
			dir("ProgramData"),
			dir("Users"),
			dir("Windows"),                    // baseline-excluded wholesale
			dir(`$Recycle.Bin`),               // baseline-excluded
			dir("System Volume Information"),  // baseline-excluded
			dir("AgentMesh"),                  // baseline-excluded
			dir("PerfLogs"),                   // baseline-excluded
			dir("GitLab-Runner"),              // baseline-excluded
			dir("Tools"),                      // extra top-level dir: slug chunk
			dir("Some Space (x64)"),           // extra top-level dir: slug chunk
			symlink("Documents and Settings"), // junction: skipped
			file("pagefile.sys"),              // file: ignored
		},
	})

	chunks, warnings := PlanChunks("windows", PlanOptions{
		SystemDrive:     "C:",
		ListDir:         listing,
		ListFixedDrives: func() ([]string, error) { return []string{`C:\`}, nil },
	})
	if len(warnings) != 0 {
		t.Errorf("unexpected warnings: %v", warnings)
	}

	got := chunkIDs(chunks)
	want := []string{
		"win-c-program-files",
		"win-c-program-files-x86",
		"win-c-programdata",
		"win-c-some-space-x64",
		"win-c-tools",
		"win-c-users",
	}
	if !reflect.DeepEqual(got, want) {
		t.Errorf("chunk ids mismatch:\n got: %v\nwant: %v", got, want)
	}

	// Deterministic ordering: sorted by id.
	sorted := append([]string{}, got...)
	sort.Strings(sorted)
	if !reflect.DeepEqual(got, sorted) {
		t.Errorf("expected sorted chunk ids, got %v", got)
	}

	// Roots are correct for the canonical chunks.
	byID := map[string]string{}
	for _, c := range chunks {
		byID[c.ID] = c.Root
	}
	if byID["win-c-program-files"] != `C:\Program Files` {
		t.Errorf("unexpected Program Files root: %q", byID["win-c-program-files"])
	}
	if byID["win-c-program-files-x86"] != `C:\Program Files (x86)` {
		t.Errorf("unexpected Program Files (x86) root: %q", byID["win-c-program-files-x86"])
	}
	if byID["win-c-tools"] != `C:\Tools` {
		t.Errorf("unexpected Tools root: %q", byID["win-c-tools"])
	}
}

// TestPlanWindowsAdditionalDrives covers extra fixed drives (D:\ etc.): one
// chunk per top-level non-excluded directory, baseline-excluded names
// skipped, and the root-chunk fallback for empty/unlistable drives.
func TestPlanWindowsAdditionalDrives(t *testing.T) {
	listing := fakeListing(map[string][]DirEntry{
		`C:\`: {dir("Program Files"), dir("Users")},
		`D:\`: {
			dir("Data"),
			dir("Windows"), // baseline-excluded name: skipped
			dir("Backup Set"),
			file("readme.txt"),
		},
		// E:\ deliberately absent -> list error -> root chunk fallback.
	})

	chunks, warnings := PlanChunks("windows", PlanOptions{
		SystemDrive: "C:",
		ListDir:     listing,
		ListFixedDrives: func() ([]string, error) {
			return []string{`C:\`, `D:\`, `E:\`}, nil
		},
	})
	if len(warnings) == 0 {
		t.Error("expected a warning for the unlistable E:\\ drive")
	}

	got := chunkIDs(chunks)
	want := []string{
		"win-c-program-files",
		"win-c-users",
		"win-d-backup-set",
		"win-d-data",
		"win-e-root",
	}
	if !reflect.DeepEqual(got, want) {
		t.Errorf("chunk ids mismatch:\n got: %v\nwant: %v", got, want)
	}
}

// TestPlanWindowsSplitUserDirs covers --split-user-dirs: C:\Users expands to
// per-user chunks (win-c-users-<slug>), All Users/Default User/Public are
// skipped, and the whole-users chunk is replaced. The per-user ROOTS must be
// properly joined ('C:\Users\alice smith', never 'C:\Usersalice smith').
func TestPlanWindowsSplitUserDirs(t *testing.T) {
	listing := fakeListing(map[string][]DirEntry{
		`C:\`: {dir("Program Files"), dir("Users")},
		`C:\Users`: {
			dir("chris"),
			dir("alice smith"),
			dir("All Users"),    // skipped (junction/baseline-covered)
			dir("Default User"), // skipped
			dir("Public"),       // skipped
			symlink("Default"),  // junction: skipped
			file("desktop.ini"),
		},
	})

	chunks, _ := PlanChunks("windows", PlanOptions{
		SystemDrive:     "C:",
		ListDir:         listing,
		ListFixedDrives: func() ([]string, error) { return []string{`C:\`}, nil },
		SplitUserDirs:   true,
	})

	got := chunkIDs(chunks)
	want := []string{
		"win-c-program-files",
		"win-c-users-alice-smith",
		"win-c-users-chris",
	}
	if !reflect.DeepEqual(got, want) {
		t.Errorf("chunk ids mismatch:\n got: %v\nwant: %v", got, want)
	}

	// Per-user roots: proper path joining with exactly one separator.
	byID := map[string]string{}
	for _, c := range chunks {
		byID[c.ID] = c.Root
	}
	if byID["win-c-users-chris"] != `C:\Users\chris` {
		t.Errorf("unexpected chris root: %q (want %q)", byID["win-c-users-chris"], `C:\Users\chris`)
	}
	if byID["win-c-users-alice-smith"] != `C:\Users\alice smith` {
		t.Errorf("unexpected alice root: %q (want %q)", byID["win-c-users-alice-smith"], `C:\Users\alice smith`)
	}
	// Canonical chunk roots keep the backslash spelling too.
	if byID["win-c-program-files"] != `C:\Program Files` {
		t.Errorf("unexpected Program Files root: %q", byID["win-c-program-files"])
	}
}

// TestWindowsJoinPath verifies the Windows path joining helper: exactly one
// backslash separator between directory and child, trailing separators not
// doubled, and the empty-directory edge case.
func TestWindowsJoinPath(t *testing.T) {
	tests := []struct{ dir, name, expected string }{
		{`C:\Users`, "Alice", `C:\Users\Alice`},         // the reported bug: was C:\UsersAlice
		{`C:\Users\`, "Alice", `C:\Users\Alice`},        // trailing separator: not doubled
		{`C:\`, "Users", `C:\Users`},                    // drive root
		{`C:\Users/alice`, "bob", `C:\Users/alice\bob`}, // mixed spelling: joined as-is
		{"", "Alice", "Alice"},                          // empty dir: the name alone
		{`C:\Users`, "", `C:\Users\`},                   // empty child: separator kept
	}
	for _, tt := range tests {
		if got := windowsJoinPath(tt.dir, tt.name); got != tt.expected {
			t.Errorf("windowsJoinPath(%q, %q) = %q, want %q", tt.dir, tt.name, got, tt.expected)
		}
	}
}

// TestPlanWindowsSplitUserDirsFallback verifies the whole-users chunk is
// kept when the Users directory cannot be listed or expands to nothing.
func TestPlanWindowsSplitUserDirsFallback(t *testing.T) {
	// Users listing fails entirely.
	listing := fakeListing(map[string][]DirEntry{
		`C:\`: {dir("Users")},
	})
	chunks, _ := PlanChunks("windows", PlanOptions{
		SystemDrive:     "C:",
		ListDir:         listing,
		ListFixedDrives: func() ([]string, error) { return []string{`C:\`}, nil },
		SplitUserDirs:   true,
	})
	if got := chunkIDs(chunks); !reflect.DeepEqual(got, []string{"win-c-users"}) {
		t.Errorf("expected whole-users fallback chunk, got %v", got)
	}

	// Users lists only skipped placeholders.
	listing2 := fakeListing(map[string][]DirEntry{
		`C:\`:      {dir("Users")},
		`C:\Users`: {dir("All Users"), dir("Public")},
	})
	chunks2, _ := PlanChunks("windows", PlanOptions{
		SystemDrive:     "C:",
		ListDir:         listing2,
		ListFixedDrives: func() ([]string, error) { return []string{`C:\`}, nil },
		SplitUserDirs:   true,
	})
	if got := chunkIDs(chunks2); !reflect.DeepEqual(got, []string{"win-c-users"}) {
		t.Errorf("expected whole-users fallback chunk, got %v", got)
	}
}

// TestPlanWindowsDriveEnumerationFallback verifies %SystemDrive% fallback
// when fixed-drive enumeration fails or returns nothing.
func TestPlanWindowsDriveEnumerationFallback(t *testing.T) {
	listing := fakeListing(map[string][]DirEntry{
		`D:\`: {dir("Data")},
	})

	chunks, warnings := PlanChunks("windows", PlanOptions{
		SystemDrive: "D:",
		ListDir:     listing,
		ListFixedDrives: func() ([]string, error) {
			return nil, fmt.Errorf("GetDriveTypeW unavailable")
		},
	})
	if len(warnings) == 0 {
		t.Error("expected a warning when drive enumeration fails")
	}
	got := chunkIDs(chunks)
	if !reflect.DeepEqual(got, []string{"win-d-data"}) {
		t.Errorf("expected fallback to system drive D:, got %v", got)
	}
}

// TestPlanWindowsSystemDriveFromEnv verifies the planner honors %SystemDrive%
// when no explicit override is given (tests run with the env var injected).
func TestPlanWindowsSystemDriveFromEnv(t *testing.T) {
	t.Setenv("SystemDrive", "E:")
	listing := fakeListing(map[string][]DirEntry{
		`E:\`: {dir("ProgramData")},
	})

	chunks, _ := PlanChunks("windows", PlanOptions{
		ListDir: listing,
		ListFixedDrives: func() ([]string, error) {
			return []string{`E:\`}, nil
		},
	})
	got := chunkIDs(chunks)
	if !reflect.DeepEqual(got, []string{"win-e-programdata"}) {
		t.Errorf("expected chunks keyed on the SystemDrive letter, got %v", got)
	}
}

// TestPlanLinuxTopLevelChunks covers the Linux plan: canonical top-level
// chunks, /proc-family and removable roots skipped, symlinked dirs
// (/bin -> /usr/bin) skipped, files ignored, deterministic ordering.
func TestPlanLinuxTopLevelChunks(t *testing.T) {
	listing := fakeListing(map[string][]DirEntry{
		"/": {
			dir("usr"),
			dir("opt"),
			dir("var"),
			dir("home"),
			dir("etc"),
			dir("srv"),
			dir("root"),
			dir("data"),     // custom root: kept
			dir("proc"),     // skipped
			dir("sys"),      // skipped
			dir("dev"),      // skipped
			dir("run"),      // skipped
			dir("tmp"),      // skipped
			dir("mnt"),      // skipped
			dir("media"),    // skipped
			symlink("bin"),  // symlink to /usr/bin: skipped
			symlink("lib"),  // skipped
			symlink("sbin"), // skipped
			file("vmlinuz"),
		},
	})

	chunks, warnings := PlanChunks("linux", PlanOptions{ListDir: listing})
	if len(warnings) != 0 {
		t.Errorf("unexpected warnings: %v", warnings)
	}

	got := chunkIDs(chunks)
	want := []string{
		"linux-data",
		"linux-etc",
		"linux-home",
		"linux-opt",
		"linux-root",
		"linux-srv",
		"linux-usr",
		"linux-var",
	}
	if !reflect.DeepEqual(got, want) {
		t.Errorf("chunk ids mismatch:\n got: %v\nwant: %v", got, want)
	}

	byID := map[string]string{}
	for _, c := range chunks {
		byID[c.ID] = c.Root
	}
	if byID["linux-usr"] != "/usr" {
		t.Errorf("unexpected /usr root: %q", byID["linux-usr"])
	}
}

// TestPlanLinuxSkipsExcludedMountRoots verifies the Linux planner never plans
// a top-level directory that dynamic mount excludes cover wholesale (a chunk
// rooted at such a mount would lose its own-root exclude to
// TranslateExcludesForChunk — target == rootRel — and be scanned in full,
// bypassing the exclusion), and reports each skip as a warning.
func TestPlanLinuxSkipsExcludedMountRoots(t *testing.T) {
	listing := fakeListing(map[string][]DirEntry{
		"/": {
			dir("usr"),
			dir("var"),
			dir("rpool"), // ZFS pool legacy mount: excluded wholesale
			dir("data"),  // NFS guest datastore mount: excluded wholesale
			dir("opt"),
		},
	})

	chunks, warnings := PlanChunks("linux", PlanOptions{
		ListDir:            listing,
		MountExcludedRoots: map[string]struct{}{"rpool": {}, "data": {}},
	})

	got := chunkIDs(chunks)
	want := []string{"linux-opt", "linux-usr", "linux-var"}
	if !reflect.DeepEqual(got, want) {
		t.Errorf("chunk ids mismatch:\n got: %v\nwant: %v", got, want)
	}
	if len(warnings) != 2 {
		t.Errorf("expected one warning per skipped excluded mount root, got %v", warnings)
	}
}

// TestPlanLinuxListError verifies a failing '/' listing yields a warning and
// an empty plan (never a panic).
func TestPlanLinuxListError(t *testing.T) {
	chunks, warnings := PlanChunks("linux", PlanOptions{
		ListDir: func(string) ([]DirEntry, error) { return nil, fmt.Errorf("permission denied") },
	})
	if len(chunks) != 0 {
		t.Errorf("expected no chunks, got %v", chunkIDs(chunks))
	}
	if len(warnings) == 0 {
		t.Error("expected a warning for the failed listing")
	}
}

// TestApplyChunkFilters covers the repeatable --chunk-id / --root filters
// (case-insensitive, AND-combined) used for targeted chunk retries.
func TestApplyChunkFilters(t *testing.T) {
	chunks := []Chunk{
		{ID: "win-c-program-files", Root: `C:\Program Files`},
		{ID: "win-c-users", Root: `C:\Users`},
		{ID: "linux-usr", Root: "/usr"},
	}

	t.Run("no filters keeps everything", func(t *testing.T) {
		got := applyChunkFilters(chunks, nil, nil, "windows")
		if len(got) != 3 {
			t.Errorf("expected all chunks, got %v", chunkIDs(got))
		}
	})

	t.Run("chunk-id filter is case-insensitive", func(t *testing.T) {
		got := applyChunkFilters(chunks, []string{"WIN-C-PROGRAM-FILES"}, nil, "windows")
		if len(got) != 1 || got[0].ID != "win-c-program-files" {
			t.Errorf("unexpected filter result: %v", chunkIDs(got))
		}
	})

	t.Run("repeatable chunk-id filter", func(t *testing.T) {
		got := applyChunkFilters(chunks, []string{"win-c-users", "linux-usr"}, nil, "windows")
		if len(got) != 2 {
			t.Errorf("expected 2 chunks, got %v", chunkIDs(got))
		}
	})

	t.Run("root filter normalizes separators", func(t *testing.T) {
		got := applyChunkFilters(chunks, nil, []string{`c/users/`}, "windows")
		if len(got) != 1 || got[0].ID != "win-c-users" {
			t.Errorf("unexpected root filter result: %v", chunkIDs(got))
		}
	})

	t.Run("root filter linux", func(t *testing.T) {
		got := applyChunkFilters(chunks, nil, []string{"/usr/"}, "linux")
		if len(got) != 1 || got[0].ID != "linux-usr" {
			t.Errorf("unexpected root filter result: %v", chunkIDs(got))
		}
	})

	t.Run("combined filters AND", func(t *testing.T) {
		got := applyChunkFilters(chunks, []string{"win-c-users"}, []string{`C:\Program Files`}, "windows")
		if len(got) != 0 {
			t.Errorf("expected empty intersection, got %v", chunkIDs(got))
		}
	})

	t.Run("blank filter values ignored", func(t *testing.T) {
		got := applyChunkFilters(chunks, []string{"  "}, []string{" "}, "windows")
		if len(got) != 3 {
			t.Errorf("blank filters should be ignored, got %v", chunkIDs(got))
		}
	})
}

// TestChunkSlug verifies deterministic slug generation for chunk ids.
func TestChunkSlug(t *testing.T) {
	tests := []struct{ input, expected string }{
		{"Program Files", "program-files"},
		{"Program Files (x86)", "program-files-x86"},
		{"System Volume Information", "system-volume-information"},
		{"$Recycle.Bin", "recycle-bin"},
		{"gitlab-runner", "gitlab-runner"},
		{"  spaced  out  ", "spaced-out"},
		{"", ""},
		{"---", ""},
		{"Ünïcode", "n-code"},
	}
	for _, tt := range tests {
		if got := chunkSlug(tt.input); got != tt.expected {
			t.Errorf("chunkSlug(%q) = %q, want %q", tt.input, got, tt.expected)
		}
	}
}

// TestNormalizeDriveLetter verifies %SystemDrive%/path drive extraction.
func TestNormalizeDriveLetter(t *testing.T) {
	tests := []struct{ input, expected string }{
		{`C:\`, "C"},
		{"c:", "C"},
		{"D", "D"},
		{"", ""},
		{"network", ""},
		{`\\server\share`, ""},
	}
	for _, tt := range tests {
		if got := normalizeDriveLetter(tt.input); got != tt.expected {
			t.Errorf("normalizeDriveLetter(%q) = %q, want %q", tt.input, got, tt.expected)
		}
	}
}

// TestWindowsTopLevelExcludesDerivedFromBaseline verifies the planner's
// top-level exclusion set is derived from the 42-entry baseline list (the
// parity list with SbomDefaultExcludes.cs stays untouched) and covers the
// known whole-tree roots.
func TestWindowsTopLevelExcludesDerivedFromBaseline(t *testing.T) {
	if len(windowsExcludes) != 42 {
		t.Errorf("expected 42 baseline windowsExcludes entries, got %d (parity list drifted!)", len(windowsExcludes))
	}
	for _, name := range []string{
		"Windows", "$Recycle.Bin", "$WinREAgent", "System Volume Information",
		"Recovery", "Config.Msi", "PerfLogs", "Documents and Settings",
		"AgentMesh", "GitLab-Runner", "OneDriveTemp", "$Windows.~WS",
		"SQL2022", "XboxGames", "SWSetup",
	} {
		if _, ok := windowsTopLevelExcludes[name]; !ok {
			t.Errorf("expected %q to be a baseline-excluded top-level root", name)
		}
	}
	// Names that are NOT whole-tree exclusions must remain plannable.
	for _, name := range []string{"Program Files", "ProgramData", "Users", "Tools"} {
		if _, ok := windowsTopLevelExcludes[name]; ok {
			t.Errorf("%q must NOT be excluded wholesale", name)
		}
	}
}

// TestPlanChunksDeterministicOrdering verifies the plan is stable across
// repeated runs with shuffled listing order.
func TestPlanChunksDeterministicOrdering(t *testing.T) {
	entries := []DirEntry{dir("Zebra"), dir("Alpha"), dir("Middle"), file("f")}

	var first []string
	for i := 0; i < 5; i++ {
		// Shuffle the listing order each iteration.
		shuffled := make([]DirEntry, len(entries))
		copy(shuffled, entries)
		for j := range shuffled {
			k := (j*7 + i*3) % len(shuffled)
			shuffled[j], shuffled[k] = shuffled[k], shuffled[j]
		}
		chunks, _ := PlanChunks("windows", PlanOptions{
			SystemDrive:     "C:",
			ListDir:         func(string) ([]DirEntry, error) { return shuffled, nil },
			ListFixedDrives: func() ([]string, error) { return []string{`C:\`}, nil },
		})
		ids := chunkIDs(chunks)
		if i == 0 {
			first = ids
			continue
		}
		if !reflect.DeepEqual(ids, first) {
			t.Fatalf("plan ordering not deterministic: %v vs %v", ids, first)
		}
	}

	if !strings.HasPrefix(first[0], "win-c-") {
		t.Errorf("unexpected first chunk: %v", first)
	}
}
