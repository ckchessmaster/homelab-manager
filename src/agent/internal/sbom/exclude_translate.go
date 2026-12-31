package sbom

import (
	"path"
	"regexp"
	"strings"
)

// Chunk-root-relative exclude translation.
//
// syft resolves --exclude patterns RELATIVE TO THE SCAN ROOT, so the baseline
// exclude lists (windowsExcludes / unixExcludes) — written for whole-disk
// scans (`dir:C:\`, `dir:/`) — must be re-rooted when syft scans a chunk
// root instead. Scanning C:\Users means './Users/All Users/**' becomes
// './All Users/**'; patterns scoped to another subtree ('./Windows/**') are
// DROPPED for that chunk so syft receives a clean, minimal exclude list.
//
// The 42 baseline windowsExcludes entries in collector.go stay untouched (the
// C# parity test with SbomDefaultExcludes.cs keeps passing); translation is a
// pure function applied per chunk at scan time.

// msysPathPattern matches MSYS/Git-Bash style drive paths ('/c/System.sav',
// '/C/Users') so they can be canonicalized to Windows form before chunk-root
// matching.
var msysPathPattern = regexp.MustCompile(`^/([a-zA-Z])(/.*)?$`)

// NormalizeWindowsPath canonicalizes a Windows path for chunk-root matching:
// MSYS/Git-Bash style '/c/System.sav' becomes 'C:\System.sav', backslashes
// become forward slashes, and the result is lexically cleaned. Comparison is
// case-insensitive on Windows, so callers may lowercase the output.
func NormalizeWindowsPath(p string) string {
	normalized := strings.TrimSpace(p)
	if normalized == "" {
		return ""
	}

	// MSYS/Git-Bash '/c/...' -> 'c:/...'
	if m := msysPathPattern.FindStringSubmatch(normalized); m != nil {
		rest := m[2]
		if rest == "" {
			rest = "/"
		}
		normalized = strings.ToUpper(m[1]) + ":" + rest
	}

	normalized = strings.ReplaceAll(normalized, `\`, `/`)

	// Uppercase a leading drive letter ('c:/...' -> 'C:/...') so the
	// canonical form is stable regardless of the caller's spelling.
	if len(normalized) >= 2 && normalized[1] == ':' && normalized[0] >= 'a' && normalized[0] <= 'z' {
		normalized = strings.ToUpper(normalized[0:1]) + normalized[1:]
	}

	normalized = path.Clean(normalized)

	// path.Clean('C:/') collapses to 'C:'; keep the canonical drive-root form.
	if len(normalized) == 2 && normalized[1] == ':' {
		normalized += "/"
	}
	return normalized
}

// TranslateExcludesForChunk re-roots root-relative baseline exclude patterns
// for a chunk scan. rootRel is the chunk root expressed relative to the scan
// scope that the baseline patterns were written against, with forward slashes
// and no leading/trailing slashes ('Users', 'Program Files', 'var/lib', or
// ” for the scope root itself).
//
// Rules (deterministic, order-preserving, deduplicated):
//   - Patterns starting '**/' or '*/' are position-independent globs and are
//     kept verbatim for every chunk.
//   - './<path>/**' patterns whose <path> lies UNDER the chunk root have the
//     root prefix stripped ('./Users/All Users/**' -> './All Users/**' when
//     scanning C:\Users).
//   - './<path>/**' patterns that would exclude the chunk root itself are
//     dropped (the planner never plans such a root; keeping the pattern would
//     only produce an empty scan).
//   - Any other './<path>/**' pattern is scoped to a different subtree and is
//     dropped ('./Windows/**' when scanning C:\Users).
func TranslateExcludesForChunk(baseline []string, rootRel string) []string {
	rootRel = normalizeRootRel(rootRel)

	var translated []string
	seen := make(map[string]struct{}, len(baseline))
	add := func(pattern string) {
		if pattern == "" {
			return
		}
		if _, dup := seen[pattern]; dup {
			return
		}
		seen[pattern] = struct{}{}
		translated = append(translated, pattern)
	}

	for _, pattern := range baseline {
		pattern = strings.TrimSpace(pattern)
		if pattern == "" {
			continue
		}

		if !strings.HasPrefix(pattern, "./") {
			// '**/...' and '*/...' globs match anywhere under the scan root.
			add(pattern)
			continue
		}

		inner := strings.TrimPrefix(pattern, "./")
		target := strings.TrimSuffix(inner, "/**")
		target = strings.TrimSuffix(target, "/")

		if rootRel == "" {
			// Scanning the scope root: baseline patterns apply verbatim.
			add(pattern)
			continue
		}

		if target == rootRel {
			// Would exclude the chunk root itself: drop (planner skips such
			// roots; an empty scan helps nobody).
			continue
		}
		if strings.HasPrefix(target, rootRel+"/") {
			// Pattern lives under the chunk root: re-root it.
			rest := strings.TrimPrefix(target, rootRel+"/")
			if rest == "" {
				continue
			}
			add("./" + rest + "/**")
			continue
		}

		// Scoped to another subtree: drop for this chunk.
	}

	return translated
}

// normalizeRootRel canonicalizes a chunk-root-relative path for translation:
// forward slashes, no leading/trailing slashes, no '.'/” segments.
func normalizeRootRel(rootRel string) string {
	rootRel = strings.ReplaceAll(strings.TrimSpace(rootRel), `\`, `/`)
	rootRel = strings.Trim(rootRel, "/")
	if rootRel == "" {
		return ""
	}
	segments := make([]string, 0, 4)
	for _, segment := range strings.Split(rootRel, "/") {
		if segment == "" || segment == "." {
			continue
		}
		segments = append(segments, segment)
	}
	return strings.Join(segments, "/")
}

// ChunkRootRelativity converts an absolute chunk root into the
// chunk-root-relative form expected by TranslateExcludesForChunk.
//
//   - Windows: the root is made absolute against its drive ('C:\Users' ->
//     'Users'); drive-letter chunks ('C:\') yield ”.
//   - Linux: the root is made absolute against '/' ('/usr' -> 'usr'); the
//     '/' root yields ”.
func ChunkRootRelativity(chunkRoot string, goos string) string {
	if goos == "windows" {
		normalized := NormalizeWindowsPath(chunkRoot)
		normalized = strings.TrimPrefix(normalized, "/")
		if len(normalized) >= 2 && normalized[1] == ':' {
			normalized = normalized[2:]
		}
		return normalizeRootRel(strings.TrimPrefix(normalized, "/"))
	}
	return normalizeRootRel(chunkRoot)
}
