//go:build !linux && !windows

package sbom

// DynamicMountExcludes is a no-op on platforms without a dedicated
// implementation: /proc/mounts does not exist there, and the exclude list is
// maintained statically (the operator-configurable ExtraExcludes cover custom
// paths on those hosts).
func DynamicMountExcludes(onFrame func(streamType, line string)) []string {
	return nil
}
