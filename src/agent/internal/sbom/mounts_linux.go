//go:build linux

package sbom

import (
	"fmt"
	"os"
)

// DynamicMountExcludes reads /proc/mounts and returns syft --exclude patterns
// for live network/virtual/container filesystems and Kubernetes/Longhorn
// storage mounts that the static per-OS exclude lists cannot know about.
// Read errors emit a non-fatal stderr frame and return nil: a missing or
// unreadable /proc/mounts must never abort SBOM collection.
func DynamicMountExcludes(onFrame func(streamType, line string)) []string {
	content, err := os.ReadFile("/proc/mounts")
	if err != nil {
		if onFrame != nil {
			onFrame("stderr", fmt.Sprintf("[SBOM] Could not read /proc/mounts for dynamic excludes: %v", err))
		}
		return nil
	}
	return parseProcMountsExcludes(string(content))
}
