//go:build linux

package packages

import (
	"context"
	"fmt"
	"os/exec"
	"strings"
	"time"
)

// inventoryCommandTimeout bounds a single package-manager inventory query.
const inventoryCommandTimeout = 60 * time.Second

// collectOsInventory builds the Tier 1 Linux inventory by detecting and running
// the host's package manager database queries in preference order:
// dpkg-query (Debian/Ubuntu), rpm (RHEL/Fedora/openSUSE), then apk
// (Alpine). The FIRST available source wins (mixed distros are rare and would
// double-count); failures of later sources degrade to warnings, never errors.
// Distro metadata comes from /etc/os-release (shared with the heartbeat
// inspectors via readOsReleaseInfo).
func collectOsInventory(ctx context.Context) (*OsInventorySnapshot, error) {
	snapshot := &OsInventorySnapshot{
		CollectedAt: time.Now().UTC(),
	}
	snapshot.OsDistro, snapshot.OsVersion, snapshot.OsCodename = readOsReleaseInfo()
	if snapshot.OsDistro == "" {
		snapshot.OsDistro = "linux"
	}

	// dpkg-query: the authoritative installed-package database on Debian family.
	if _, err := exec.LookPath("dpkg-query"); err == nil {
		pkgs, err := runDpkgInventory(ctx)
		if err == nil {
			snapshot.Sources = []string{"dpkg-query"}
			snapshot.Packages = pkgs
			return snapshot, nil
		}
		snapshot.Warnings = append(snapshot.Warnings, fmt.Sprintf("dpkg-query inventory failed: %v", err))
	}

	// rpm: RHEL/Fedora/openSUSE family.
	if _, err := exec.LookPath("rpm"); err == nil {
		pkgs, err := runRpmInventory(ctx)
		if err == nil {
			snapshot.Sources = []string{"rpm"}
			snapshot.Packages = pkgs
			return snapshot, nil
		}
		snapshot.Warnings = append(snapshot.Warnings, fmt.Sprintf("rpm inventory failed: %v", err))
	}

	// apk: Alpine (no versioned database query beyond `apk info`; best-effort).
	if _, err := exec.LookPath("apk"); err == nil {
		pkgs, err := runApkInventory(ctx)
		if err == nil {
			snapshot.Sources = []string{"apk"}
			snapshot.Packages = pkgs
			return snapshot, nil
		}
		snapshot.Warnings = append(snapshot.Warnings, fmt.Sprintf("apk inventory failed: %v", err))
	}

	if len(snapshot.Sources) == 0 {
		snapshot.Sources = []string{}
	}
	if len(snapshot.Packages) == 0 && len(snapshot.Warnings) == 0 {
		snapshot.Warnings = append(snapshot.Warnings, "no supported package manager database found (dpkg-query/rpm/apk)")
	}
	return snapshot, nil
}

// runDpkgInventory runs dpkg-query and parses its tab-separated output.
func runDpkgInventory(ctx context.Context) ([]InstalledPackage, error) {
	runCtx, cancel := context.WithTimeout(ctx, inventoryCommandTimeout)
	defer cancel()

	cmd := exec.CommandContext(runCtx, "dpkg-query",
		"-W", "-f=${Package}\t${Version}\t${Architecture}\t${Status}\n")
	out, err := cmd.Output()
	if err != nil {
		return nil, fmt.Errorf("dpkg-query exited with error: %w", err)
	}
	return parseDpkgQueryOutput(string(out)), nil
}

// runRpmInventory runs rpm -qa with an explicit query format.
func runRpmInventory(ctx context.Context) ([]InstalledPackage, error) {
	runCtx, cancel := context.WithTimeout(ctx, inventoryCommandTimeout)
	defer cancel()

	cmd := exec.CommandContext(runCtx, "rpm",
		"-qa", "--qf", "%{NAME}\t%{VERSION}-%{RELEASE}\t%{ARCH}\t%{VENDOR}\n")
	out, err := cmd.Output()
	if err != nil {
		return nil, fmt.Errorf("rpm exited with error: %w", err)
	}
	return parseRpmQaOutput(string(out)), nil
}

// runApkInventory runs `apk info -v` (fallback parsing: one
// '<name>-<version>' token per line).
func runApkInventory(ctx context.Context) ([]InstalledPackage, error) {
	runCtx, cancel := context.WithTimeout(ctx, inventoryCommandTimeout)
	defer cancel()

	cmd := exec.CommandContext(runCtx, "apk", "info", "-v")
	out, err := cmd.Output()
	if err != nil {
		return nil, fmt.Errorf("apk info exited with error: %w", err)
	}

	pkgs := parseApkInfoOutput(string(out))
	// Defensive: strip any stray CR left by mixed line endings.
	for i := range pkgs {
		pkgs[i].Name = strings.TrimSpace(pkgs[i].Name)
		pkgs[i].Version = strings.TrimSpace(pkgs[i].Version)
	}
	return pkgs, nil
}
