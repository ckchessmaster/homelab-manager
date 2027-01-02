package sbom

import (
	"strconv"
	"strings"
)

// Dynamic mount excludes: Linux /proc/mounts is the authoritative list of live
// network/virtual/container filesystems and Kubernetes storage mounts, which
// the static per-OS exclude lists cannot know about (kube-host-02's Longhorn
// CSI volumes live under /data/kubelet/plugins/... on plain ext4 block devices).
// The parser below is platform-independent (unit-tested on every OS); the
// /proc/mounts reader itself is linux-only (mounts_linux.go) with a no-op
// stub elsewhere (mounts_other.go).

// mountExcludedPrefixes are mount points already covered by the static exclude
// lists (virtual filesystem roots plus /mnt, /media, /tmp): skipping them keeps
// the dynamic list small and non-overlapping.
var mountExcludedPrefixes = []string{
	"/proc",
	"/sys",
	"/dev",
	"/run",
	"/tmp",
	"/mnt",
	"/media",
}

// mountExcludedFSTypes are filesystem types whose mounts are ALWAYS excluded:
// virtual filesystems, container/storage overlays, and network mounts holding
// live data (or crashing syft when crawled). The "fuse." prefix is checked
// separately and covers fuse.lxcfs, fuse.sshfs, fuse.gvfsd-fuse, etc.
var mountExcludedFSTypes = []string{
	"nfs", "nfs4", "cifs", "smb3",
	"overlay", "overlay2", "squashfs",
	"tmpfs", "devtmpfs", "proc", "sysfs", "cgroup", "cgroup2",
	"autofs", "nsfs", "debugfs", "tracefs", "securityfs", "pstore", "bpf",
	"configfs", "mqueue", "hugetlbfs", "rpc_pipefs",
	"ceph", "glusterfs", "9p",
	// ZFS datasets: on Proxmox ZFS-root hosts every pool dataset is a full
	// filesystem subtree (rpool/data holds CT subvolumes subvol-<id>/rootfs and
	// VM disks vm-<id>/disk-N; snapshots live under .zfs/snapshot). Pool names
	// and mount points are operator-chosen, so a static './rpool/**' would miss
	// custom pools — the fstype check catches every mounted ZFS dataset
	// regardless of where it is mounted. 'zfu' is the OpenZFS FUSE variant.
	// The scan root '/' itself (a ZFS dataset on ZFS-root hosts) is already
	// skipped by isCoveredByMountExclusion.
	"zfs", "zfu",
}

// mountPathMarkers are path substrings marking a mount as live Kubernetes /
// Longhorn storage REGARDLESS of filesystem type (Longhorn PVC volumes are
// plain ext4/xfs block devices, so fs-type matching alone misses them): CSI
// plugin trees, pod volume trees, globalmount endpoints, and Longhorn dirs.
var mountPathMarkers = []string{
	"/kubelet/plugins/",
	"/kubelet/pods/",
	"/globalmount",
	"/longhorn/",
}

// parseProcMountsExcludes converts the contents of /proc/mounts into syft
// --exclude patterns. Pure function (unit-testable on any OS): unescapes the
// octal \040/\011/\012/\134 escapes /proc/mounts uses for spaces/tabs/newlines/
// backslashes, skips the scan root and already-covered prefixes, and emits
// root-relative './<mount>/**' patterns for network/virtual filesystems and
// Kubernetes/Longhorn storage mounts. Duplicate mount points collapse to one
// pattern; the returned order follows /proc/mounts.
func parseProcMountsExcludes(content string) []string {
	var excludes []string
	seen := make(map[string]struct{})

	for _, line := range strings.Split(content, "\n") {
		line = strings.TrimSpace(line)
		if line == "" {
			continue
		}
		// /proc/mounts fields: device mountpoint fstype options dump freq.
		fields := strings.Fields(line)
		if len(fields) < 3 {
			continue
		}
		mountPoint := unescapeProcMountField(fields[1])
		fsType := fields[2]

		if isCoveredByMountExclusion(mountPoint) {
			continue
		}
		if !shouldExcludeMount(fsType, mountPoint) {
			continue
		}

		pattern := "./" + strings.TrimPrefix(mountPoint, "/") + "/**"
		if _, dup := seen[pattern]; dup {
			continue
		}
		seen[pattern] = struct{}{}
		excludes = append(excludes, pattern)
	}

	return excludes
}

// isCoveredByMountExclusion reports whether a mount point is the scan root or
// already covered by the static exclude lists (virtual filesystem roots,
// /mnt, /media, /tmp), so the dynamic list never duplicates them.
func isCoveredByMountExclusion(mountPoint string) bool {
	if mountPoint == "/" {
		return true
	}
	for _, prefix := range mountExcludedPrefixes {
		if mountPoint == prefix || strings.HasPrefix(mountPoint, prefix+"/") {
			return true
		}
	}
	return false
}

// shouldExcludeMount reports whether a mount should be excluded from the syft
// scan: virtual/network/container filesystems by TYPE, and Kubernetes/Longhorn
// storage mounts by PATH (block-backed ext4/xfs volumes such as Longhorn CSI
// globalmounts).
func shouldExcludeMount(fsType, mountPoint string) bool {
	if strings.HasPrefix(fsType, "fuse.") {
		return true
	}
	for _, fs := range mountExcludedFSTypes {
		if fsType == fs {
			return true
		}
	}
	for _, marker := range mountPathMarkers {
		if strings.Contains(mountPoint, marker) {
			return true
		}
	}
	return false
}

// unescapeProcMountField decodes the octal escapes /proc/mounts uses for
// characters that cannot appear literally in its space-separated fields:
// \040 (space), \011 (tab), \012 (newline), \134 (backslash).
func unescapeProcMountField(field string) string {
	if !strings.Contains(field, `\`) {
		return field
	}
	var b strings.Builder
	b.Grow(len(field))
	for i := 0; i < len(field); i++ {
		if field[i] == '\\' && i+4 <= len(field) {
			if v, err := strconv.ParseUint(field[i+1:i+4], 8, 8); err == nil {
				b.WriteByte(byte(v))
				i += 3
				continue
			}
		}
		b.WriteByte(field[i])
	}
	return b.String()
}
