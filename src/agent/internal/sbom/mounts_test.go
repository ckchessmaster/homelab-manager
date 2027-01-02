package sbom

import (
	"strings"
	"testing"
)

// TestParseProcMountsExcludes covers the /proc/mounts -> syft --exclude
// translation: network/virtual filesystems by TYPE, Kubernetes/Longhorn storage
// mounts by PATH (plain ext4 CSI globalmounts), octal-escaped spaces, duplicate
// collapsing, and skipping the scan root plus already-covered static prefixes.
func TestParseProcMountsExcludes(t *testing.T) {
	content := strings.Join([]string{
		// Scan root: never excluded.
		"overlay / overlay rw,relatime,lowerdir=/,upperdir=/o 0 0",
		// Already-covered static roots: skipped (no dynamic duplicates).
		"tmpfs /tmp tmpfs rw,nosuid 0 0",
		"devtmpfs /dev devtmpfs rw 0 0",
		"shm /dev/shm tmpfs rw 0 0",
		"proc /proc proc rw 0 0",
		// Plain ext4 data mount with no marker: NOT excluded (real software
		// data that syft should catalog).
		"/dev/sda2 /home ext4 rw,relatime 0 0",
		// Longhorn CSI globalmount on plain ext4: excluded by PATH marker even
		// though the fs type is not in the virtual/network list.
		"/dev/longhorn/pvc-abc123 /data/kubelet/plugins/kubernetes.io/csi/driver.longhorn.io/pvc-abc123/globalmount ext4 rw 0 0",
		// Live pod volume tree under a custom kubelet root: PATH marker.
		"/dev/mapper/longhorn-pvc-xyz /data/kubelet/pods/xyz/volumes kubernetes.io~empty-dir rw 0 0",
		// Network mount: excluded by fs type.
		"nas.example.com:/exports /srv/nfs nfs4 rw 0 0",
		// FUSE mirror (lxcfs): excluded by the fuse.* prefix.
		"lxcfs /var/lib/lxcfs fuse.lxcfs rw 0 0",
		// Proxmox ZFS pool dataset (CT/VM subvolumes): excluded by fs type even
		// though the mount point is operator-chosen.
		"rpool/data /rpool/data zfs rw,relatime,xattr,posixacl 0 0",
		// Octal-escaped space in the mount point (\040 = space).
		"/dev/sdb1 /data/my\\040volume nfs rw 0 0",
		// Duplicate mount point: collapses to a single pattern.
		"nas.example.com:/exports /srv/nfs nfs4 rw 0 0",
		// Malformed/short lines: skipped without panicking.
		"",
		"garbage",
	}, "\n")

	excludes := parseProcMountsExcludes(content)
	joined := strings.Join(excludes, "\n")

	for _, expected := range []string{
		"./data/kubelet/plugins/kubernetes.io/csi/driver.longhorn.io/pvc-abc123/globalmount/**",
		"./data/kubelet/pods/xyz/volumes/**",
		"./srv/nfs/**",
		"./var/lib/lxcfs/**",
		"./rpool/data/**",
		"./data/my volume/**",
	} {
		if !strings.Contains(joined, expected) {
			t.Errorf("expected dynamic excludes to contain %q, got:\n%s", expected, joined)
		}
	}

	// Exactly one pattern for the duplicated mount point.
	if n := strings.Count(joined, "./srv/nfs/**"); n != 1 {
		t.Errorf("expected ./srv/nfs/** exactly once, got %d", n)
	}

	for _, forbidden := range []string{
		"./**",      // scan root must never be excluded
		"./tmp/**",  // covered by static excludes
		"./dev/**",  // covered by static excludes (incl. /dev/shm)
		"./proc/**", // covered by static excludes
		"./home/**", // plain ext4 data: keep scanning
	} {
		if strings.Contains(joined, forbidden) {
			t.Errorf("dynamic excludes must not contain %q, got:\n%s", forbidden, joined)
		}
	}
}

// TestParseProcMountsExcludesEmpty verifies empty/garbage input yields no
// patterns (a missing or truncated /proc/mounts must never break collection).
func TestParseProcMountsExcludesEmpty(t *testing.T) {
	for _, content := range []string{"", "\n", "   \n\n", "onlyone field"} {
		if got := parseProcMountsExcludes(content); len(got) != 0 {
			t.Errorf("expected no excludes for %q, got %v", content, got)
		}
	}
}

func TestUnescapeProcMountField(t *testing.T) {
	tests := []struct {
		name     string
		input    string
		expected string
	}{
		{"plain", "/var/lib/kubelet", "/var/lib/kubelet"},
		{"space escape", "/data/my\\040volume", "/data/my volume"},
		{"tab escape", "/data/my\\011volume", "/data/my\tvolume"},
		{"newline escape", "/data/my\\012volume", "/data/my\nvolume"},
		{"backslash escape", "/data/my\\134volume", "/data/my\\volume"},
		{"multiple escapes", "/a\\040b\\040c", "/a b c"},
		{"trailing incomplete escape kept literal", "/data/vol\\04", "/data/vol\\04"},
		{"stray backslash kept literal", `/data/vol\x`, `/data/vol\x`},
	}

	for _, tt := range tests {
		t.Run(tt.name, func(t *testing.T) {
			if got := unescapeProcMountField(tt.input); got != tt.expected {
				t.Errorf("unescapeProcMountField(%q) = %q, want %q", tt.input, got, tt.expected)
			}
		})
	}
}
