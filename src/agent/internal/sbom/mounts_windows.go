//go:build windows

package sbom

import (
	"context"
	"encoding/binary"
	"errors"
	"fmt"
	"io/fs"
	"os"
	"path/filepath"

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

	// maxReparseDataBufferSize is MAXIMUM_REPARSE_DATA_BUFFER_SIZE (ntifs.h):
	// the largest REPARSE_DATA_BUFFER a reparse point can produce. Smaller
	// buffers make DeviceIoControl fail with ERROR_INSUFFICIENT_BUFFER for
	// mount points and Cloud Files placeholders (long substitute names),
	// which breaks cloud-placeholder tag detection.
	maxReparseDataBufferSize = 16384

	// reparseDataBufferHeaderSize is the fixed REPARSE_DATA_BUFFER header:
	// ReparseTag (UINT32) + ReparseDataLength (UINT32). The tag read by
	// readReparseTag is the header's first little-endian UINT32; everything
	// after it is the provider-specific payload (PrintName/PathBuffer/...).
	reparseDataBufferHeaderSize = 8
	reparseTagOffset            = 0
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
			// Unreadable entry: record it as a pre-flight exclude + warning
			// sample and KEEP WALKING (permission denials must never abort the
			// chunk). SkipDir is returned ONLY for an errored directory
			// (semantically correct: do not descend); returning it for a
			// non-directory (reparse point / unreadable FILE) would abort the
			// entire parent directory's remaining entries.
			if rel, relOK := chunkRelative(chunkRoot, path); relOK {
				entries = append(entries, preflightEntry{RelPath: rel, StatErr: true})
			}
			if d == nil {
				return nil
			}
			if preflightWalkErrorSkipDir(d.IsDir()) {
				return fs.SkipDir
			}
			return nil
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
// regardless of how the root was spelled. The case-insensitive prefix trim
// lives in the pure, cross-platform chunkRelativeFromNormalized so the
// original casing of the walked path is preserved (see its doc comment).
func chunkRelative(chunkRoot, path string) (string, bool) {
	return chunkRelativeFromNormalized(NormalizeWindowsPath(chunkRoot), NormalizeWindowsPath(path))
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

	// Properly sized buffer: MAXIMUM_REPARSE_DATA_BUFFER_SIZE (16384). A small
	// buffer (the old 32 bytes) truncated the REPARSE_DATA_BUFFER and failed
	// the CTL for any reparse point whose payload exceeds it (mount points,
	// Cloud Files placeholders with long substitute names), silently breaking
	// cloud-placeholder detection.
	var buffer [maxReparseDataBufferSize]byte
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
	if returned < reparseDataBufferHeaderSize {
		return 0, errors.New("reparse data buffer too short")
	}
	// REPARSE_DATA_BUFFER layout: the first UINT32 (little-endian) is
	// ReparseTag; the remaining bytes are the provider-specific payload.
	tag := binary.LittleEndian.Uint32(buffer[reparseTagOffset : reparseTagOffset+4])
	return tag, nil
}
