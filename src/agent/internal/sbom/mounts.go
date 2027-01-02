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
	// NOTE: 'zfs'/'zfu' are deliberately NOT listed here — their exclusion is
	// path-guarded (see shouldExcludeMount): a blanket fs-type rule would drop
	// real OS paths on split-dataset ZFS-on-root hosts.
}

// linuxHostOSMountDirs are the canonical Linux FHS top-level directories. A
// zfs/zfu dataset mounted at one of them is part of the HOST OS — split-dataset
// ZFS-on-root layouts mount rpool/var at /var, rpool/usr at /usr, rpool/home at
// /home, ... — and carries the real dpkg/rpm inventory, so those mounts are
// never excluded. ZFS datasets mounted OUTSIDE these paths (Proxmox pool legacy
// mounts like rpool at /rpool or tank at /tank, custom pool names, guest
// datastores) are foreign storage trees and are excluded.
var linuxHostOSMountDirs = map[string]struct{}{
	"bin": {}, "boot": {}, "dev": {}, "etc": {}, "home": {}, "lib": {},
	"lib32": {}, "lib64": {}, "libx32": {}, "media": {}, "mnt": {},
	"opt": {}, "proc": {}, "root": {}, "run": {}, "sbin": {}, "srv": {},
	"sys": {}, "tmp": {}, "usr": {}, "var": {},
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
// root-relative './<mount>/**' patterns for network/virtual filesystems,
// Kubernetes/Longhorn storage mounts, and ZFS datasets mounted outside
// canonical OS paths (see shouldExcludeMount). Duplicate mount points collapse
// to one pattern; the returned order follows /proc/mounts.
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
// scan: virtual/network/container filesystems by TYPE, Kubernetes/Longhorn
// storage mounts by PATH (block-backed ext4/xfs volumes such as Longhorn CSI
// globalmounts), and ZFS datasets by PATH GUARD (foreign storage pools only —
// never datasets mounted at canonical OS paths).
func shouldExcludeMount(fsType, mountPoint string) bool {
	if strings.HasPrefix(fsType, "fuse.") {
		return true
	}
	if fsType == "zfs" || fsType == "zfu" {
		// ZFS datasets are foreign guest/storage trees ONLY when mounted outside
		// the OS root: Proxmox pool legacy mounts (rpool at /rpool, tank at
		// /tank, operator-chosen pool names) expose the whole pool tree — CT
		// subvolumes subvol-<id>/rootfs and VM disks vm-<id>/disk-N — to the
		// scanner. Datasets mounted at canonical FHS paths (/, /var, /usr,
		// /home, /opt, ...) are the host OS on split-dataset ZFS-on-root
		// layouts: excluding them would silently wipe the real OS/dpkg
		// inventory. The scan root '/' is covered by
		// isCoveredByMountExclusion before this runs.
		return !isHostOSMountPath(mountPoint)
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

// isHostOSMountPath reports whether a mount point sits at a canonical Linux
// FHS top-level directory ('/var', '/usr/lib/...', '/home'), i.e. the dataset
// is part of the host OS rather than an added storage pool or guest datastore.
// The scan root '/' is part of the OS by definition. Only the FIRST path
// segment is consulted: a dataset mounted anywhere under an OS directory is
// treated as OS-adjacent (the static exclude list still skips known-dangerous
// subtrees such as /var/lib/lxc and /var/lib/vz).
func isHostOSMountPath(mountPoint string) bool {
	if mountPoint == "/" {
		return true
	}
	trimmed := strings.TrimPrefix(mountPoint, "/")
	if idx := strings.IndexByte(trimmed, '/'); idx >= 0 {
		trimmed = trimmed[:idx]
	}
	_, ok := linuxHostOSMountDirs[trimmed]
	return ok
}

// excludedTopLevelMounts derives the top-level directory names (directly under
// '/') that dynamic exclude patterns cover WHOLESALE — patterns of the form
// './<name>/**' with no deeper path ('./rpool/**', './tank/**'). The Linux
// chunk planner never plans these as chunks: TranslateExcludesForChunk
// necessarily drops a chunk's own-root exclude pattern (target == rootRel),
// so an excluded top-level mount planned as a chunk would be scanned in full,
// bypassing the exclusion. Deeper patterns ('./var/lib/longhorn/**') re-root
// correctly inside their parent chunk and are NOT returned. Glob segments
// ('./**') are defensive no-ops: the parser emits only literal mount paths.
func excludedTopLevelMounts(patterns []string) map[string]struct{} {
	out := make(map[string]struct{}, len(patterns))
	for _, pattern := range patterns {
		inner := strings.TrimPrefix(strings.TrimSpace(pattern), "./")
		inner = strings.TrimSuffix(inner, "/**")
		if inner == "" || strings.ContainsRune(inner, '/') || strings.ContainsRune(inner, '*') {
			continue
		}
		out[inner] = struct{}{}
	}
	return out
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
