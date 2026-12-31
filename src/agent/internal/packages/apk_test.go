package packages

import (
	"strings"
	"testing"
)

// TestParseApkVersionList covers the `apk version -l '<'` pending-upgrade
// parser: counts, name/version split (dashes inside names preserved), and
// malformed-line tolerance.
func TestParseApkVersionList(t *testing.T) {
	output := strings.Join([]string{
		"openssl-3.1.4-r5<{3.1.4-r6",
		"py3-pip-24.0-r0<{24.0-r1",
		"busybox-1.36.1-r29<{1.36.1-r30",
		// Malformed / non-upgrade lines are ignored:
		"",
		"no-separator-here",
		"broken-1.0<{",
	}, "\n")

	summary := parseApkVersionList(output)
	if summary.PackageManager != "apk" {
		t.Errorf("expected packageManager 'apk', got %q", summary.PackageManager)
	}
	if summary.UpgradableCount != 3 {
		t.Errorf("expected 3 upgradable packages, got %d", summary.UpgradableCount)
	}
	if len(summary.SecurityPackages) != 3 {
		t.Fatalf("expected 3 security package refs, got %d", len(summary.SecurityPackages))
	}

	byName := map[string]SecurityPackageRef{}
	for _, ref := range summary.SecurityPackages {
		byName[ref.Name] = ref
	}
	if ref, ok := byName["openssl"]; !ok || ref.InstalledVersion != "openssl-3.1.4-r5" || ref.CandidateVersion != "3.1.4-r6" {
		t.Errorf("unexpected openssl ref: %+v", ref)
	}
	if _, ok := byName["py3-pip"]; !ok {
		t.Error("expected py3-pip (dash inside name preserved)")
	}
}

func TestParseApkVersionListEmpty(t *testing.T) {
	summary := parseApkVersionList("")
	if summary.UpgradableCount != 0 || summary.PackageManager != "apk" {
		t.Errorf("unexpected empty summary: %+v", summary)
	}
}

func TestParseApkVersionLine(t *testing.T) {
	name, installed, candidate, ok := parseApkVersionLine("openssl-3.1.4-r5<{3.1.4-r6")
	if !ok || name != "openssl" || installed != "openssl-3.1.4-r5" || candidate != "3.1.4-r6" {
		t.Errorf("unexpected parse result: (%q, %q, %q, %v)", name, installed, candidate, ok)
	}

	if _, _, _, ok := parseApkVersionLine("garbage"); ok {
		t.Error("expected garbage line to be rejected")
	}
}
