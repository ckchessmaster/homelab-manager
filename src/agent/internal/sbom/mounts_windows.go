//go:build windows

package sbom

import (
	"context"
	"errors"
	"fmt"
	"io/fs"
	"os"
	"path/filepath"
	"strings"

	"golang.org/x/sys/windows"
)

// DynamicMountExcludes is a no-op on Windows: /proc/mounts does not exist
// there, and the Windows exclude list is maintained statically (the baseline
// windowsExcludes plus operator-configurable ExtraExcludes cover custom
// paths). The Windows chunk-root safety mechanism is the pre-flight scanner
// below instead.
func DynamicMountExcludes(onFrame func(streamType, line string)) []string {
	return nil
}

// Windows reparse/CTL constants used by the pre-flight scanner.
const (
	fsctlGetReparsePoint     = 0x000900A8
	fileFlagOpenReparsePoint = 0x00200000
	fileFlagBackupSemantics  = 0x02000000
	openExisting             = 3
	fileShareRead            = 0x00000001
	fileShareWrite           = 0x00000002
	reparseDataBufferMinSize = 16
	reparseTagOffset         = 0
)

// preflightScanChunkRoot walks chunkRoot (bounded by maxPreflightEntries) and
// collects the unsafe paths syft must not index: NTFS reparse points/junction
// loops (including legacy loops and vendor links like System.sav), broken
// symlinks/unreadable readlinks, and OneDrive/Cloud Files placeholders (never
// hydrated during indexing). Per-file permission denials are skipped WITHOUT
// failing the chunk — syft itself tolerates 'Access is denied' warnings.
//
// Errors here are non-fatal: a failed pre-flight scan yields zero excludes
// and a warning; the syft scan still runs with the baseline excludes.
func preflightScanChunkRoot(ctx context.Context, chunkRoot string, onFrame func(streamType, line string)) preflightResult {
	entries := make([]preflightEntry, 0, 1024)
	capped := false

	walkErr := filepath.WalkDir(chunkRoot, func(path string, d fs.DirEntry, err error) error {
		if err != nil {
			// Unreadable directory: record it and keep walking siblings
			// (permission denials must never abort the chunk).
			if rel, relOK := chunkRelative(chunkRoot, path); relOK {
				entries = append(entries, preflightEntry{RelPath: rel, StatErr: true})
			}
			if d == nil {
				return nil
			}
			return fs.SkipDir
		}
		if ctx.Err() != nil {
			return ctx.Err()
		}
		if len(entries) >= maxPreflightEntries {
			capped = true
			return fs.SkipAll
		}
		if path == chunkRoot {
			return nil
		}

		rel, relOK := chunkRelative(chunkRoot, path)
		if !relOK {
			return nil
		}

		entry := preflightEntry{RelPath: rel}

		// Symlink/readlink state (broken links like .antigravitycli).
		if d.Type()&fs.ModeSymlink != 0 {
			entry.IsSymlink = true
			if _, readErr := os.Readlink(path); readErr != nil {
				entry.ReadlinkErr = true
			}
		}

		// File attributes (reparse point / offline / recall flags).
		attrs, attrErr := windows.GetFileAttributes(windows.StringToUTF16Ptr(path))
		if attrErr != nil {
			entry.StatErr = true
			entries = append(entries, entry)
			return nil
		}
		entry.Attributes = attrs

		// Reparse tag: required to tell a cloud-files placeholder (which must
		// never be hydrated) from an ordinary junction. Best-effort: a failed
		// tag read leaves the attribute-based checks in place.
		if attrs&FileAttributeReparsePoint != 0 {
			if tag, tagErr := readReparseTag(path); tagErr == nil {
				entry.ReparseTag = tag
			}
		}

		entries = append(entries, entry)

		// Do not descend into reparse points (junction loops) or symlinks:
		// the exclude pattern already covers the whole subtree.
		if d.IsDir() && (attrs&FileAttributeReparsePoint != 0 || d.Type()&fs.ModeSymlink != 0) {
			return fs.SkipDir
		}
		return nil
	})

	result := computePreflightExcludes(entries)
	if capped {
		result.Capped = true
	}
	if walkErr != nil && !errors.Is(walkErr, context.Canceled) {
		if onFrame != nil {
			onFrame("stderr", fmt.Sprintf("[SBOM] Pre-flight scan warning for %s: %v", chunkRoot, walkErr))
		}
	}
	if result.Capped && onFrame != nil {
		onFrame("stderr", "[SBOM] Pre-flight scan hit its safety cap; some unsafe paths may not be excluded")
	}
	return result
}

// chunkRelative converts an absolute walked path to a slash-separated path
// relative to the chunk root. MSYS/Git-Bash style paths ('/c/System.sav') are
// canonicalized via NormalizeWindowsPath first so chunk-root matching works
// regardless of how the root was spelled.
func chunkRelative(chunkRoot, path string) (string, bool) {
	rootNorm := strings.TrimRight(NormalizeWindowsPath(chunkRoot), "/")
	pathNorm := strings.TrimRight(NormalizeWindowsPath(path), "/")
	if rootNorm == "" {
		return "", false
	}
	if !strings.EqualFold(pathNorm, rootNorm) &&
		!strings.HasPrefix(strings.ToLower(pathNorm), strings.ToLower(rootNorm)+"/") {
		return "", false
	}
	rel := strings.TrimPrefix(pathNorm, rootNorm)
	rel = strings.TrimPrefix(rel, "/")
	return rel, rel != ""
}

// readReparseTag opens path with FILE_FLAG_OPEN_REPARSE_POINT and reads the
// REPARSE_DATA_BUFFER header to extract the reparse tag (used to identify
// Cloud Files placeholders in the 0x9000001A-0x9000601A range).
func readReparseTag(path string) (uint32, error) {
	pathPtr, err := windows.UTF16PtrFromString(path)
	if err != nil {
		return 0, err
	}

	handle, err := windows.CreateFile(
		pathPtr,
		0, // query attributes only
		fileShareRead|fileShareWrite,
		nil,
		openExisting,
		fileFlagOpenReparsePoint|fileFlagBackupSemantics,
		0,
	)
	if err != nil {
		return 0, err
	}
	defer func() { _ = windows.CloseHandle(handle) }()

	var buffer [reparseDataBufferMinSize + 16]byte
	var returned uint32
	err = windows.DeviceIoControl(
		handle,
		fsctlGetReparsePoint,
		nil,
		0,
		&buffer[0],
		uint32(len(buffer)),
		&returned,
		nil,
	)
	if err != nil {
		return 0, err
	}
	if returned < 4 {
		return 0, errors.New("reparse data buffer too short")
	}
	tag := uint32(buffer[reparseTagOffset]) |
		uint32(buffer[reparseTagOffset+1])<<8 |
		uint32(buffer[reparseTagOffset+2])<<16 |
		uint32(buffer[reparseTagOffset+3])<<24
	return tag, nil
}
