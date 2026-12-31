//go:build !windows

package sbom

import (
	"context"
)

// preflightScanChunkRoot is a no-op on non-Windows platforms: the NTFS
// reparse-point / cloud-placeholder hazards the Windows pre-flight scanner
// guards against do not exist there (Linux uses the /proc/mounts dynamic
// excludes instead, and syft tolerates unreadable paths on its own).
func preflightScanChunkRoot(_ context.Context, _ string, _ func(streamType, line string)) preflightResult {
	return preflightResult{}
}
