package packages

import (
	"encoding/json"
	"strings"
	"testing"
)

// TestParseDpkgQueryOutput covers the dpkg-query -W tab-separated parser:
// only 'install ok installed' rows are kept; config-files/deinstall-ok rows
// are dropped; malformed rows are skipped.
func TestParseDpkgQueryOutput(t *testing.T) {
	output := strings.Join([]string{
		"openssl\t3.0.13-0ubuntu3.5\tamd64\tinstall ok installed",
		"curl\t8.5.0-2ubuntu10\tamd64\tinstall ok installed",
		// Non-installed statuses must be dropped:
		"vim-common\t2:9.1.0016-1ubuntu2\tall\tconfig-files",
		"old-pkg\t1.0\tamd64\tdeinstall ok config-files",
		// Malformed rows:
		"",
		"missing-fields\t1.0",
		"\tno-name\t1.0\tamd64\tinstall ok installed",
	}, "\n")

	pkgs := parseDpkgQueryOutput(output)
	if len(pkgs) != 2 {
		t.Fatalf("expected 2 installed packages, got %d: %+v", len(pkgs), pkgs)
	}
	if pkgs[0].Name != "openssl" || pkgs[0].Version != "3.0.13-0ubuntu3.5" || pkgs[0].Architecture != "amd64" || pkgs[0].Source != "dpkg" {
		t.Errorf("unexpected first package: %+v", pkgs[0])
	}
	if pkgs[1].Name != "curl" {
		t.Errorf("unexpected second package: %+v", pkgs[1])
	}
}

func TestParseDpkgQueryOutputEmpty(t *testing.T) {
	for _, input := range []string{"", "\n", "   \n"} {
		if got := parseDpkgQueryOutput(input); len(got) != 0 {
			t.Errorf("expected no packages for %q, got %v", input, got)
		}
	}
}

// TestParseRpmQaOutput covers the rpm -qa --qf parser (vendor -> publisher,
// version-release kept verbatim).
func TestParseRpmQaOutput(t *testing.T) {
	output := strings.Join([]string{
		"glibc\t2.38-30.fc39\tx86_64\tFedora Project",
		"kernel\t6.5.6-300.fc39\tx86_64\tFedora Project",
		// Malformed rows:
		"",
		"single-field",
	}, "\n")

	pkgs := parseRpmQaOutput(output)
	if len(pkgs) != 2 {
		t.Fatalf("expected 2 packages, got %d: %+v", len(pkgs), pkgs)
	}
	if pkgs[0].Name != "glibc" || pkgs[0].Version != "2.38-30.fc39" || pkgs[0].Publisher != "Fedora Project" || pkgs[0].Source != "rpm" {
		t.Errorf("unexpected first package: %+v", pkgs[0])
	}
	if pkgs[1].Version != "6.5.6-300.fc39" {
		t.Errorf("unexpected version: %+v", pkgs[1])
	}
}

// TestParseApkInfoOutput covers the `apk info -v` fallback parser: versions
// are the trailing dash-digit segment; names may contain dashes; unversioned
// tokens keep an empty version.
func TestParseApkInfoOutput(t *testing.T) {
	output := strings.Join([]string{
		"musl-1.2.4-r2",
		"py3-pip-24.0-r0",
		"alpine-baselayout-3.4.3-r5",
		"busybox-extras",
		"",
	}, "\n")

	pkgs := parseApkInfoOutput(output)
	if len(pkgs) != 4 {
		t.Fatalf("expected 4 packages, got %d: %+v", len(pkgs), pkgs)
	}

	byName := map[string]InstalledPackage{}
	for _, p := range pkgs {
		byName[p.Name] = p
	}
	if p, ok := byName["musl"]; !ok || p.Version != "1.2.4-r2" || p.Source != "apk" {
		t.Errorf("unexpected musl entry: %+v", p)
	}
	if p, ok := byName["py3-pip"]; !ok || p.Version != "24.0-r0" {
		t.Errorf("expected name 'py3-pip' (dash inside name preserved), got %+v", p)
	}
	if p, ok := byName["busybox-extras"]; !ok || p.Version != "" {
		t.Errorf("expected unversioned token kept with empty version, got %+v", p)
	}
}

// TestParseWingetListOutput covers the winget list table parser: header and
// dashes lines skipped, columns split on 2+ spaces, positional fallback for
// short rows.
func TestParseWingetListOutput(t *testing.T) {
	output := strings.Join([]string{
		"Name                                    Id                                    Version         Available     Source",
		"-----------------------------------------------------------------------------------",
		"7-Zip 24.09 (x64)                       7zip.7zip                             24.09           24.09         winget",
		"Google Chrome                           Google.Chrome                         120.0.6099.105  120.0.6099.105 winget",
		"PowerShell                              Microsoft.PowerShell                  7.4.0            7.4.1         winget",
		// Short row (no Id column): Name  Version  Source
		"Mystery Tool                            1.2.3                                 winget",
	}, "\n")

	pkgs := parseWingetListOutput(output)
	if len(pkgs) != 4 {
		t.Fatalf("expected 4 packages, got %d: %+v", len(pkgs), pkgs)
	}
	if pkgs[0].Name != "7-Zip 24.09 (x64)" || pkgs[0].Version != "24.09" || pkgs[0].Source != "winget" {
		t.Errorf("unexpected first package: %+v", pkgs[0])
	}
	if pkgs[1].Version != "120.0.6099.105" {
		t.Errorf("unexpected chrome version: %+v", pkgs[1])
	}
	last := pkgs[3]
	if last.Name != "Mystery Tool" || last.Version != "1.2.3" || last.Source != "winget" {
		t.Errorf("unexpected short-row package: %+v", last)
	}
}

func TestParseWingetListOutputHeaderOnly(t *testing.T) {
	output := "Name    Id    Version    Available    Source\n--------    --    -------    ---------    ------\n"
	if got := parseWingetListOutput(output); len(got) != 0 {
		t.Errorf("expected no packages for header-only output, got %v", got)
	}
}

// TestDedupeInstalledPackages verifies (name, version) deduplication with
// case-insensitive name matching and first-seen order preservation.
func TestDedupeInstalledPackages(t *testing.T) {
	input := []InstalledPackage{
		{Name: "Google Chrome", Version: "120.0", Source: "registry:HKLM"},
		{Name: "google chrome", Version: "120.0", Source: "registry:HKLM\\WOW6432Node"},
		{Name: "Google Chrome", Version: "119.0", Source: "winget"},
		{Name: "7-Zip", Version: "24.09", Source: "registry:HKLM"},
		{Name: "7-Zip", Version: "24.09", Source: "winget"},
	}

	got := DedupeInstalledPackages(input)
	if len(got) != 3 {
		t.Fatalf("expected 3 unique packages, got %d: %+v", len(got), got)
	}
	if got[0].Source != "registry:HKLM" {
		t.Errorf("expected first-seen entry to win, got %+v", got[0])
	}
	if got[1].Version != "119.0" {
		t.Errorf("expected distinct version kept, got %+v", got[1])
	}
	if got[2].Name != "7-Zip" {
		t.Errorf("unexpected third package: %+v", got[2])
	}

	if DedupeInstalledPackages(nil) != nil {
		t.Error("expected nil for empty input")
	}
}

// TestNormalizeInstallDate covers the yyyymmdd -> YYYY-MM-DD normalization
// and pass-through of already-canonical or unusual values.
func TestNormalizeInstallDate(t *testing.T) {
	tests := []struct{ input, expected string }{
		{"20240501", "2024-05-01"},
		{"2024-05-01", "2024-05-01"},
		{"", ""},
		{"  20231231  ", "2023-12-31"},
		{"not-a-date", "not-a-date"},
		{"202405", "202405"},
	}
	for _, tt := range tests {
		if got := NormalizeInstallDate(tt.input); got != tt.expected {
			t.Errorf("NormalizeInstallDate(%q) = %q, want %q", tt.input, got, tt.expected)
		}
	}
}

// TestOsInventorySnapshotJSONContract verifies the camelCase wire contract of
// the uploaded snapshot (the API binds against these exact field names).
func TestOsInventorySnapshotJSONContract(t *testing.T) {
	snapshot := OsInventorySnapshot{
		OsDistro:  "windows",
		OsVersion: "22H2",
		Sources:   []string{"registry"},
		Packages: []InstalledPackage{
			{Name: "7-Zip", Version: "24.09", Publisher: "Igor Pavlov", Architecture: "x64", Source: "registry:HKLM", InstallDate: "2024-05-01"},
		},
	}

	raw, err := json.Marshal(snapshot)
	if err != nil {
		t.Fatalf("marshal failed: %v", err)
	}
	rawStr := string(raw)
	for _, field := range []string{"collectedAt", "osDistro", "osVersion", "osCodename", "sources", "packages"} {
		if !strings.Contains(rawStr, `"`+field+`"`) {
			t.Errorf("snapshot JSON missing field %q: %s", field, rawStr)
		}
	}
	for _, field := range []string{"name", "version", "publisher", "architecture", "source", "installDate"} {
		if !strings.Contains(rawStr, `"`+field+`"`) {
			t.Errorf("package JSON missing field %q: %s", field, rawStr)
		}
	}

	// The gzip wrapper must produce a valid gzip stream.
	gz, err := jsonMarshalGzip(snapshot)
	if err != nil {
		t.Fatalf("gzip marshal failed: %v", err)
	}
	if len(gz) == 0 || gz[0] != 0x1f || gz[1] != 0x8b {
		t.Errorf("expected gzip magic bytes, got % x", gz[:min(2, len(gz))])
	}
}
