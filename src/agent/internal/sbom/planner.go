package sbom

import (
	"os"
	"path"
	"regexp"
	"sort"
	"strings"
)

// letterDrivePrefix matches a leading '<letter>/' drive spelling used by
// operator-supplied --root filters ('c/users' meaning C:\Users).
var letterDrivePrefix = regexp.MustCompile(`^[a-zA-Z]/`)

// Chunked SBOM planning (Tier 2): the monolithic `syft dir:C:\` scan is
// replaced by deterministic per-top-level-directory chunks so a single
// hostile subtree (junction loops, cloud placeholders, permission-denied
// trees) can never stall the whole run, and finished chunks upload
// immediately instead of waiting for a full-disk scan.
//
// Planning is PURE and cross-platform: every filesystem interaction goes
// through injectable functions (PlanOptions.ListDir / ListFixedDrives), so
// the discovery logic is unit-tested on every OS and the Windows-specific
// drive enumeration lives behind build tags (planner_windows.go).

// Chunk is one unit of a chunked SBOM run.
type Chunk struct {
	// ID is the deterministic chunk identifier (e.g. 'win-c-program-files',
	// 'linux-usr'). It is stable across runs so the backend can correlate
	// chunk reports and operators can retry a single chunk with --chunk-id.
	ID string
	// Root is the filesystem path syft scans for this chunk (e.g.
	// 'C:\Program Files' or '/usr').
	Root string
}

// DirEntry is one top-level directory listing entry produced by the injected
// listDir function.
type DirEntry struct {
	Name      string
	IsDir     bool
	IsSymlink bool
}

// PlanOptions controls chunk discovery. All function fields are optional;
// nil falls back to the platform implementation (os.ReadDir / fixed-drive
// enumeration), which keeps the planner testable with synthetic listings.
type PlanOptions struct {
	// ChunkIDs restricts the plan to these chunk ids (repeatable
	// '--chunk-id'; case-insensitive). Empty means no filtering.
	ChunkIDs []string
	// Roots restricts the plan to chunks whose root equals one of these
	// paths (repeatable '--root'; normalized, case-insensitive on Windows).
	// Empty means no filtering.
	Roots []string
	// SplitUserDirs expands C:\Users into per-user sub-chunks
	// (win-c-users-<slug>) instead of one whole-users chunk.
	SplitUserDirs bool
	// SystemDrive overrides the system drive letter (e.g. 'C'); empty falls
	// back to %SystemDrive% then 'C'.
	SystemDrive string
	// ListDir lists one directory's entries (injected in tests).
	ListDir func(dirPath string) ([]DirEntry, error)
	// ListFixedDrives enumerates local fixed drive roots like 'C:\'
	// (injected in tests; platform implementation on Windows).
	ListFixedDrives func() ([]string, error)
	// MountExcludedRoots are top-level Linux directory NAMES (directly under
	// '/', no leading slash — e.g. 'rpool') that dynamic mount excludes cover
	// wholesale (network/virtual filesystems, ZFS pool legacy mounts,
	// Kubernetes storage). The Linux planner never plans them as chunks:
	// TranslateExcludesForChunk necessarily drops a chunk's own-root exclude
	// pattern (target == rootRel), so an excluded top-level mount planned as a
	// chunk would be scanned in full, bypassing the exclusion. Ignored on
	// Windows (dynamic mount excludes are Linux-only). Injected in tests;
	// CollectChunked derives it from DynamicMountExcludes.
	MountExcludedRoots map[string]struct{}
}

// linuxSkipDirs are top-level directories never planned as Linux chunks:
// virtual filesystems, volatile state, and removable/network mount points
// (mirrors mountExcludedPrefixes plus the /proc-family roots).
var linuxSkipDirs = map[string]struct{}{
	"proc":  {},
	"sys":   {},
	"dev":   {},
	"run":   {},
	"tmp":   {},
	"mnt":   {},
	"media": {},
}

// windowsUserSkipDirs are per-user directory names skipped when expanding
// C:\Users with SplitUserDirs: the NTFS junctions/mirror profiles that are
// already covered by the baseline excludes (All Users, Default User) plus
// Public (shared placeholder tree).
var windowsUserSkipDirs = map[string]struct{}{
	"All Users":    {},
	"Default User": {},
	"Public":       {},
}

// windowsTopLevelExcludes derives the set of top-level directory names
// already excluded wholesale by the baseline windowsExcludes (patterns of
// the form './<Name>/**' with no further path segment). Deriving it from the
// baseline list keeps the planner and the exclude parity list in lockstep:
// the 42 baseline entries stay untouched and chunk roots they cover are
// never planned.
var windowsTopLevelExcludes = deriveWindowsTopLevelExcludes(windowsExcludes)

func deriveWindowsTopLevelExcludes(patterns []string) map[string]struct{} {
	out := make(map[string]struct{})
	for _, pattern := range patterns {
		if !strings.HasPrefix(pattern, "./") || !strings.HasSuffix(pattern, "/**") {
			continue
		}
		name := pattern[2 : len(pattern)-3]
		if name == "" || strings.Contains(name, "/") || strings.Contains(name, "*") {
			continue
		}
		out[name] = struct{}{}
	}
	return out
}

// canonicalWindowsChunkIDs maps the well-known system-drive top-level
// directories to their deterministic chunk ids. Other top-level directories
// get stable slug ids ('win-<drive>-<slug>') so coverage is never dropped.
var canonicalWindowsChunkIDs = map[string]string{
	"Program Files":       "win-c-program-files",
	"Program Files (x86)": "win-c-program-files-x86",
	"ProgramData":         "win-c-programdata",
	"Users":               "win-c-users",
}

// PlanChunks discovers the deterministic chunk plan for the platform, sorted
// by chunk id. Warnings (unreadable directories, drive enumeration failures)
// are returned alongside; they never fail the plan.
func PlanChunks(goos string, opts PlanOptions) ([]Chunk, []string) {
	var chunks []Chunk
	var warnings []string

	if goos == "windows" {
		chunks, warnings = planWindowsChunks(opts)
	} else {
		chunks, warnings = planLinuxChunks(opts)
	}

	chunks = applyChunkFilters(chunks, opts.ChunkIDs, opts.Roots, goos)
	sort.Slice(chunks, func(i, j int) bool { return chunks[i].ID < chunks[j].ID })
	return chunks, warnings
}

// planWindowsChunks enumerates local fixed drives and emits one chunk per
// meaningful top-level directory. The system drive gets the deterministic
// canonical chunks (plus per-user expansion when SplitUserDirs is set);
// additional fixed drives emit one chunk per top-level non-excluded directory
// (or a single root chunk when the drive has no usable directories).
func planWindowsChunks(opts PlanOptions) ([]Chunk, []string) {
	var chunks []Chunk
	var warnings []string

	listDir := opts.ListDir
	if listDir == nil {
		listDir = osListDir
	}

	systemLetter := normalizeDriveLetter(opts.SystemDrive)
	if systemLetter == "" {
		systemLetter = normalizeDriveLetter(os.Getenv("SystemDrive"))
	}
	if systemLetter == "" {
		systemLetter = "C"
	}

	drives := []string{}
	if opts.ListFixedDrives != nil {
		listed, err := opts.ListFixedDrives()
		if err == nil {
			drives = listed
		} else {
			warnings = append(warnings, "fixed drive enumeration failed, falling back to system drive: "+err.Error())
		}
	} else if platformDrives, err := defaultListFixedDrives(); err == nil {
		drives = platformDrives
	} else {
		warnings = append(warnings, "fixed drive enumeration failed, falling back to system drive: "+err.Error())
	}
	if len(drives) == 0 {
		drives = []string{systemLetter + `:\`}
	}

	for _, driveRoot := range drives {
		letter := normalizeDriveLetter(driveRoot)
		if letter == "" {
			continue
		}
		root := letter + `:\`

		entries, err := listDir(root)
		if err != nil {
			warnings = append(warnings, "could not list "+root+": "+err.Error())
			// Additional drives still get a root chunk so coverage is not
			// silently dropped; the system drive root is not planned as a
			// whole-drive chunk (the canonical chunks replace it).
			if letter != systemLetter {
				chunks = append(chunks, Chunk{ID: "win-" + strings.ToLower(letter) + "-root", Root: root})
			}
			continue
		}

		if letter == systemLetter {
			chunks = append(chunks, planWindowsSystemDriveChunks(root, entries, opts, listDir)...)
			continue
		}

		// Additional fixed drive: one chunk per top-level non-excluded
		// directory, or a root chunk when nothing usable remains.
		driveChunks := planWindowsAdditionalDriveChunks(letter, root, entries)
		if len(driveChunks) == 0 {
			driveChunks = []Chunk{{ID: "win-" + strings.ToLower(letter) + "-root", Root: root}}
		}
		chunks = append(chunks, driveChunks...)
	}

	return chunks, warnings
}

// planWindowsSystemDriveChunks emits the deterministic top-level chunks for
// the system drive (C:\ by default), expanding C:\Users per user when
// SplitUserDirs is set.
func planWindowsSystemDriveChunks(root string, entries []DirEntry, opts PlanOptions, listDir func(string) ([]DirEntry, error)) []Chunk {
	var chunks []Chunk
	drive := strings.ToLower(normalizeDriveLetter(root))

	for _, entry := range sortedDirEntries(entries) {
		if !entry.IsDir || entry.IsSymlink {
			continue
		}
		if _, excluded := windowsTopLevelExcludes[entry.Name]; excluded {
			continue
		}
		fullPath := windowsJoinPath(root, entry.Name)

		if entry.Name == "Users" && opts.SplitUserDirs {
			chunks = append(chunks, planWindowsUserChunks(windowsJoinPath(root, entry.Name), drive, listDir)...)
			continue
		}

		// The deterministic canonical chunk ids ('win-c-program-files' etc.)
		// are pinned to the C: system drive; hosts installed on another drive
		// get stable slug ids keyed on their actual drive letter so coverage
		// is never dropped and ids never collide across drives.
		id, canonical := canonicalWindowsChunkIDs[entry.Name]
		if !canonical || drive != "c" {
			id = "win-" + drive + "-" + chunkSlug(entry.Name)
		}
		chunks = append(chunks, Chunk{ID: id, Root: fullPath})
	}

	return chunks
}

// planWindowsUserChunks expands the C:\Users directory into per-user
// sub-chunks, skipping the junctioned/placeholder profiles (All Users,
// Default User, Public) that the baseline excludes already cover. usersRoot
// is the FULL Users directory path (e.g. `C:\Users`); the directory listing
// is injected so the expansion is testable on every OS.
func planWindowsUserChunks(usersRoot, drive string, listDir func(string) ([]DirEntry, error)) []Chunk {
	var chunks []Chunk

	entries, err := listDir(usersRoot)
	if err != nil {
		// Cannot expand: fall back to the whole-users chunk so coverage is
		// never silently dropped.
		return []Chunk{{ID: "win-" + drive + "-users", Root: usersRoot}}
	}

	for _, entry := range sortedDirEntries(entries) {
		if !entry.IsDir || entry.IsSymlink {
			continue
		}
		if _, skip := windowsUserSkipDirs[entry.Name]; skip {
			continue
		}
		chunks = append(chunks, Chunk{
			ID:   "win-" + drive + "-users-" + chunkSlug(entry.Name),
			Root: windowsJoinPath(usersRoot, entry.Name),
		})
	}

	if len(chunks) == 0 {
		// Every profile was a placeholder: keep the whole-users chunk.
		return []Chunk{{ID: "win-" + drive + "-users", Root: usersRoot}}
	}
	return chunks
}

// planWindowsAdditionalDriveChunks emits one chunk per top-level non-excluded
// directory on a non-system fixed drive.
func planWindowsAdditionalDriveChunks(letter, root string, entries []DirEntry) []Chunk {
	var chunks []Chunk
	drive := strings.ToLower(letter)

	for _, entry := range sortedDirEntries(entries) {
		if !entry.IsDir || entry.IsSymlink {
			continue
		}
		if _, excluded := windowsTopLevelExcludes[entry.Name]; excluded {
			continue
		}
		chunks = append(chunks, Chunk{
			ID:   "win-" + drive + "-" + chunkSlug(entry.Name),
			Root: windowsJoinPath(root, entry.Name),
		})
	}
	return chunks
}

// planLinuxChunks emits deterministic top-level chunks under / for existing
// non-excluded directories (virtual/volatile/removable roots are skipped;
// symlinked directories such as /bin -> /usr/bin are skipped to avoid
// double-scanning their targets).
func planLinuxChunks(opts PlanOptions) ([]Chunk, []string) {
	var chunks []Chunk
	var warnings []string

	listDir := opts.ListDir
	if listDir == nil {
		listDir = osListDir
	}

	entries, err := listDir("/")
	if err != nil {
		warnings = append(warnings, "could not list /: "+err.Error())
		return nil, warnings
	}

	for _, entry := range sortedDirEntries(entries) {
		if !entry.IsDir || entry.IsSymlink {
			continue
		}
		if _, skip := linuxSkipDirs[entry.Name]; skip {
			continue
		}
		if _, skip := opts.MountExcludedRoots[entry.Name]; skip {
			// An excluded mount planned as a chunk would lose its own-root
			// exclude to TranslateExcludesForChunk and be scanned in full;
			// skipping it here keeps the chunked plan consistent with the
			// whole-root scan, where './<mount>/**' applies directly.
			warnings = append(warnings, "top-level directory /"+entry.Name+" is an excluded mount: skipped")
			continue
		}
		chunks = append(chunks, Chunk{
			ID:   "linux-" + chunkSlug(entry.Name),
			Root: "/" + entry.Name,
		})
	}

	return chunks, warnings
}

// applyChunkFilters keeps only the chunks matching the repeatable --chunk-id
// and --root filters (both optional; AND-combined when both are set).
func applyChunkFilters(chunks []Chunk, chunkIDs, roots []string, goos string) []Chunk {
	if len(chunkIDs) == 0 && len(roots) == 0 {
		return chunks
	}

	idSet := make(map[string]struct{}, len(chunkIDs))
	for _, id := range chunkIDs {
		id = strings.TrimSpace(id)
		if id != "" {
			idSet[strings.ToLower(id)] = struct{}{}
		}
	}
	rootSet := make(map[string]struct{}, len(roots))
	for _, root := range roots {
		normalized := NormalizeChunkRoot(root, goos)
		if normalized != "" {
			rootSet[strings.ToLower(normalized)] = struct{}{}
		}
	}

	var filtered []Chunk
	for _, chunk := range chunks {
		if len(idSet) > 0 {
			if _, ok := idSet[strings.ToLower(chunk.ID)]; !ok {
				continue
			}
		}
		if len(rootSet) > 0 {
			if _, ok := rootSet[strings.ToLower(NormalizeChunkRoot(chunk.Root, goos))]; !ok {
				continue
			}
		}
		filtered = append(filtered, chunk)
	}
	return filtered
}

// NormalizeChunkRoot canonicalizes a chunk root path for filter comparison:
// backslashes and forward slashes are unified, the path is cleaned, and
// trailing separators are stripped. On Windows the drive-letter prefix is
// DROPPED ('C:\Users' -> 'Users', 'c:/users/' -> 'users') so operator-supplied
// '--root' filters and chunk roots compare on equal footing regardless of
// whether the caller spelled the drive. Windows comparisons are
// case-insensitive (callers lowercase the result).
func NormalizeChunkRoot(root, goos string) string {
	normalized := strings.TrimSpace(root)
	if normalized == "" {
		return ""
	}
	if goos == "windows" {
		normalized = strings.ReplaceAll(normalized, `\`, `/`)
		// Drop the 'C:' drive prefix (with or without a following slash).
		if len(normalized) >= 2 && normalized[1] == ':' {
			normalized = strings.TrimPrefix(normalized[2:], "/")
		} else if letterDrivePrefix.MatchString(normalized) {
			// Operator filters may spell the drive without the colon
			// ('c/users' meaning C:\Users); treat a leading single-letter +
			// separator segment as the drive too.
			normalized = letterDrivePrefix.ReplaceAllString(normalized, "")
		}
	}
	normalized = path.Clean(normalized)
	normalized = strings.TrimRight(normalized, `/`)
	if normalized == "" {
		return ""
	}
	return normalized
}

// windowsJoinPath joins a Windows directory path and a child name with
// exactly one backslash separator ('C:\Users' + 'alice' -> 'C:\Users\alice').
// Plain concatenation would produce 'C:\Usersalice'; filepath.Join cannot be
// used because the planner also builds Windows paths on non-Windows hosts
// (unit tests), where it would mangle the backslash spelling.
func windowsJoinPath(dir, name string) string {
	if dir == "" {
		return name
	}
	if strings.HasSuffix(dir, `\`) || strings.HasSuffix(dir, "/") {
		return dir + name
	}
	return dir + `\` + name
}

// chunkSlug converts a directory name into a stable, URL-safe chunk id
// fragment: lowercase, non-alphanumeric runs collapsed to single dashes,
// leading/trailing dashes trimmed ('Program Files (x86)' -> 'program-files-x86').
func chunkSlug(name string) string {
	var b strings.Builder
	prevWasSeparator := false
	for _, r := range strings.ToLower(name) {
		if (r >= 'a' && r <= 'z') || (r >= '0' && r <= '9') {
			if prevWasSeparator && b.Len() > 0 {
				b.WriteByte('-')
			}
			b.WriteRune(r)
			prevWasSeparator = false
		} else if b.Len() > 0 {
			prevWasSeparator = true
		}
	}
	return b.String()
}

// sortedDirEntries returns directory entries sorted by name (deterministic
// chunk ordering regardless of filesystem enumeration order).
func sortedDirEntries(entries []DirEntry) []DirEntry {
	sorted := make([]DirEntry, len(entries))
	copy(sorted, entries)
	sort.Slice(sorted, func(i, j int) bool { return sorted[i].Name < sorted[j].Name })
	return sorted
}

// normalizeDriveLetter extracts a single upper-case drive letter from a path
// or %SystemDrive% value ('C:\', 'c:', 'D' -> 'C', 'D'), or "" when absent.
func normalizeDriveLetter(value string) string {
	v := strings.TrimSpace(value)
	if v == "" {
		return ""
	}
	v = strings.TrimRight(v, `\/`)
	if len(v) >= 2 && v[len(v)-1] == ':' {
		v = v[:len(v)-1]
	}
	if len(v) != 1 {
		return ""
	}
	r := v[0]
	if r >= 'a' && r <= 'z' {
		return strings.ToUpper(v)
	}
	if r >= 'A' && r <= 'Z' {
		return v
	}
	return ""
}

// osListDir is the default injected listDir implementation: os.ReadDir
// mapped onto DirEntry (symlinks detected from the lstat mode bits, never
// followed).
func osListDir(dirPath string) ([]DirEntry, error) {
	entries, err := os.ReadDir(dirPath)
	if err != nil {
		return nil, err
	}
	out := make([]DirEntry, 0, len(entries))
	for _, e := range entries {
		out = append(out, DirEntry{
			Name:      e.Name(),
			IsDir:     e.IsDir(),
			IsSymlink: e.Type()&os.ModeSymlink != 0,
		})
	}
	return out, nil
}
