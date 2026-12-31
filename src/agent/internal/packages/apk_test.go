package packages

import (
	"strings"
	"testing"
)

// TestParseApkVersionList covers the `apk version -l '<'` pending-upgrade
// parser against REALISTIC Alpine output: each line is
// '<name>-<installed> < <name>-<candidate>' with the two full package atoms
// separated by ' < '. Asserts the upgradable count, name extraction (dashes
// inside names preserved), and that InstalledVersion/CandidateVersion carry
// the VERSION ONLY (never the package name).
func TestParseApkVersionList(t *testing.T) {
	output := strings.Join([]string{
		"openssl-3.1.4-r5 < openssl-3.1.4-r6",
		"musl-1.2.4_r2 < musl-1.2.5_r0",
		"py3-pip-24.0-r0 < py3-pip-24.1-r0",
		"busybox-1.36.1-r29 < busybox-1.37.0-r19",
		"libstdc++-14.2.1_git20240309-r0 < libstdc++-14.2.1_git20241014-r0",
		// Malformed / non-upgrade lines are ignored:
		"",
		"no-separator-here",
		"broken-1.0 <",
		"< broken-2.0",
		"no-version-here < also-no-version",
	}, "\n")

	summary := parseApkVersionList(output)
	if summary.PackageManager != "apk" {
		t.Errorf("expected packageManager 'apk', got %q", summary.PackageManager)
	}
	if summary.UpgradableCount != 5 {
		t.Errorf("expected 5 upgradable packages, got %d", summary.UpgradableCount)
	}
	if len(summary.SecurityPackages) != 5 {
		t.Fatalf("expected 5 security package refs, got %d", len(summary.SecurityPackages))
	}

	byName := map[string]SecurityPackageRef{}
	for _, ref := range summary.SecurityPackages {
		byName[ref.Name] = ref
	}

	if ref, ok := byName["openssl"]; !ok || ref.InstalledVersion != "3.1.4-r5" || ref.CandidateVersion != "3.1.4-r6" {
		t.Errorf("unexpected openssl ref: %+v", ref)
	}
	if ref, ok := byName["musl"]; !ok || ref.InstalledVersion != "1.2.4_r2" || ref.CandidateVersion != "1.2.5_r0" {
		t.Errorf("unexpected musl ref (underscore revision): %+v", ref)
	}
	// Dash inside the name preserved; versions carry no package name.
	if ref, ok := byName["py3-pip"]; !ok || ref.InstalledVersion != "24.0-r0" || ref.CandidateVersion != "24.1-r0" {
		t.Errorf("unexpected py3-pip ref: %+v", ref)
	}
	if ref, ok := byName["busybox"]; !ok || ref.InstalledVersion != "1.36.1-r29" || ref.CandidateVersion != "1.37.0-r19" {
		t.Errorf("unexpected busybox ref: %+v", ref)
	}
	if ref, ok := byName["libstdc++"]; !ok || ref.InstalledVersion != "14.2.1_git20240309-r0" || ref.CandidateVersion != "14.2.1_git20241014-r0" {
		t.Errorf("unexpected libstdc++ ref: %+v", ref)
	}

	// No version field may contain its package name (wire contract).
	for _, ref := range summary.SecurityPackages {
		if strings.Contains(ref.InstalledVersion, ref.Name) || strings.Contains(ref.CandidateVersion, ref.Name) {
			t.Errorf("version field for %q still contains the package name: installed=%q candidate=%q",
				ref.Name, ref.InstalledVersion, ref.CandidateVersion)
		}
	}
}

func TestParseApkVersionListEmpty(t *testing.T) {
	summary := parseApkVersionList("")
	if summary.UpgradableCount != 0 || summary.PackageManager != "apk" {
		t.Errorf("unexpected empty summary: %+v", summary)
	}
}

func TestParseApkVersionLine(t *testing.T) {
	// Realistic Alpine line: both atoms are full package tokens.
	name, installed, candidate, ok := parseApkVersionLine("openssl-3.1.4-r5 < openssl-3.1.4-r6")
	if !ok || name != "openssl" || installed != "3.1.4-r5" || candidate != "3.1.4-r6" {
		t.Errorf("unexpected parse result: (%q, %q, %q, %v)", name, installed, candidate, ok)
	}

	// Underscore revision + dotted name.
	name, installed, candidate, ok = parseApkVersionLine("musl-1.2.4_r2 < musl-1.2.5_r0")
	if !ok || name != "musl" || installed != "1.2.4_r2" || candidate != "1.2.5_r0" {
		t.Errorf("unexpected musl parse result: (%q, %q, %q, %v)", name, installed, candidate, ok)
	}

	// Dashed name with digits: split at the LAST dash-digit boundary.
	name, installed, candidate, ok = parseApkVersionLine("php83-php-8.3.8-r0 < php83-php-8.3.14-r0")
	if !ok || name != "php83-php" || installed != "8.3.8-r0" || candidate != "8.3.14-r0" {
		t.Errorf("unexpected php83-php parse result: (%q, %q, %q, %v)", name, installed, candidate, ok)
	}

	// Rejected lines: no separator, empty sides, unparseable versions.
	for _, garbage := range []string{
		"garbage",
		"broken-1.0 <",
		"< broken-2.0",
		"no-version < also-no-version",
		"-1.0 < -2.0",
	} {
		if _, _, _, ok := parseApkVersionLine(garbage); ok {
			t.Errorf("expected %q to be rejected", garbage)
		}
	}
}
