//go:build !linux

package sbom

// DynamicMountExcludes is a no-op on non-Linux platforms: /proc/mounts does
// not exist there, and the Windows exclude list is maintained statically (the
// operator-configurable ExtraExcludes cover custom paths on those hosts).
func DynamicMountExcludes(onFrame func(streamType, line string)) []string {
	return nil
}
