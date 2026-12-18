package packages

import (
	"testing"
)

func TestParseDnfCheckUpdate(t *testing.T) {
	tests := []struct {
		name             string
		fixture          string
		wantUpgradable   int
		wantVersions     map[string]string
	}{
		{
			name: "fedora updates",
			fixture: `dnf    4.3.0-1.fc38    x86_64    fc38
kernel-core    6.5.0-1.fc38    x86_64    fedora
glibc    2.37-10.fc38    x86_64    updates
`,
			wantUpgradable: 3,
			wantVersions: map[string]string{
				"dnf":         "4.3.0-1.fc38",
				"kernel-core": "6.5.0-1.fc38",
				"glibc":       "2.37-10.fc38",
			},
		},
		{
			name: "skips Security header and blank lines",
			fixture: `
Security:
dnf    4.3.0-1.fc38    x86_64    fc38

`,
			wantUpgradable: 1,
			wantVersions: map[string]string{
				"dnf": "4.3.0-1.fc38",
			},
		},
		{
			name:           "empty output",
			fixture:        "",
			wantUpgradable: 0,
			wantVersions:   map[string]string{},
		},
	}

	for _, tt := range tests {
		t.Run(tt.name, func(t *testing.T) {
			count, versions := parseDnfCheckUpdate(tt.fixture)
			if count != tt.wantUpgradable {
				t.Errorf("upgradable count: want %d, got %d", tt.wantUpgradable, count)
			}
			if len(versions) != len(tt.wantVersions) {
				t.Errorf("version map size: want %d, got %d", len(tt.wantVersions), len(versions))
			}
			for name, want := range tt.wantVersions {
				if got := versions[name]; got != want {
					t.Errorf("version[%q]: want %q, got %q", name, want, got)
				}
			}
		})
	}
}

func TestParseDnfUpdateinfoList_RHSA(t *testing.T) {
	fixture := `RHSA-2024:1234  Critical/Sec.  dnf-0:4.3.0-1.fc38  x86_64  rhel
RHBA-2024:5678  Moderate  kernel-core-6.5.0-1.fc38  x86_64  rhel
`
	versions := map[string]string{
		"dnf":         "4.3.0-1.fc38",
		"kernel-core": "6.5.0-1.fc38",
	}

	refs := parseDnfUpdateinfoList(fixture, versions)
	if len(refs) != 2 {
		t.Fatalf("expected 2 advisories, got %d", len(refs))
	}

	rhsa := refs[0]
	if rhsa.AdvisoryId != "RHSA-2024:1234" {
		t.Errorf("advisory id: want RHSA-2024:1234, got %q", rhsa.AdvisoryId)
	}
	if rhsa.Severity != "Critical" {
		t.Errorf("severity: want Critical, got %q", rhsa.Severity)
	}
	if rhsa.Name != "dnf" {
		t.Errorf("package name: want dnf, got %q", rhsa.Name)
	}
	if rhsa.InstalledVersion != "4.3.0-1.fc38" || rhsa.CandidateVersion != "4.3.0-1.fc38" {
		t.Errorf("versions not enriched from check-update map: installed=%q candidate=%q",
			rhsa.InstalledVersion, rhsa.CandidateVersion)
	}
	if !rhsa.IsSecurity {
		t.Error("advisory entries should be flagged isSecurity")
	}

	rhba := refs[1]
	if rhba.AdvisoryId != "RHBA-2024:5678" {
		t.Errorf("advisory id: want RHBA-2024:5678, got %q", rhba.AdvisoryId)
	}
	if rhba.Severity != "Moderate" {
		t.Errorf("severity: want Moderate, got %q", rhba.Severity)
	}
	if rhba.Name != "kernel-core" {
		t.Errorf("package name: want kernel-core, got %q", rhba.Name)
	}
}

func TestParseDnfUpdateinfoList_FedoraAndOracle(t *testing.T) {
	fixture := `FEDORA-2024-abc123def456 Critical dnf-4.3.0-1.fc38 x86_64
ELBA-2024:1234 dnf-0:4.3.0-1.fc38 x86_64 fc38 dnf-updates
`
	refs := parseDnfUpdateinfoList(fixture, map[string]string{"dnf": "4.3.0-1.fc38"})
	if len(refs) != 2 {
		t.Fatalf("expected 2 advisories, got %d", len(refs))
	}

	fedora := refs[0]
	if fedora.AdvisoryId != "FEDORA-2024-abc123def456" {
		t.Errorf("advisory id: want FEDORA-2024-abc123def456, got %q", fedora.AdvisoryId)
	}
	if fedora.Severity != "Critical" {
		t.Errorf("severity: want Critical, got %q", fedora.Severity)
	}
	if fedora.Name != "dnf" {
		t.Errorf("package name: want dnf, got %q", fedora.Name)
	}

	elba := refs[1]
	if elba.AdvisoryId != "ELBA-2024:1234" {
		t.Errorf("advisory id: want ELBA-2024:1234, got %q", elba.AdvisoryId)
	}
	if elba.Severity != "" {
		t.Errorf("ELBA line has no severity, want empty, got %q", elba.Severity)
	}
	if elba.Name != "dnf" {
		t.Errorf("package name: want dnf, got %q", elba.Name)
	}
	if elba.InstalledVersion != "4.3.0-1.fc38" {
		t.Errorf("installed version: want 4.3.0-1.fc38, got %q", elba.InstalledVersion)
	}
}

func TestParseDnfUpdateinfoList_Dedup(t *testing.T) {
	fixture := `RHSA-2024:1234  Critical  dnf-0:4.3.0-1.fc38  x86_64  rhel
RHSA-2024:1234  Critical  dnf-0:4.3.0-1.fc38  x86_64  rhel
`
	refs := parseDnfUpdateinfoList(fixture, nil)
	if len(refs) != 1 {
		t.Errorf("expected duplicate advisory deduped to 1, got %d", len(refs))
	}
}

func TestAdvisoryPackageName(t *testing.T) {
	tests := []struct {
		token    string
		wantName string
		wantOK   bool
	}{
		{"dnf-0:4.3.0-1.fc38", "dnf", true},
		{"kernel-core-6.5.0-1.fc38", "kernel-core", true},
		{"glibc-2.37-10.fc38", "glibc", true},
		{"x86_64", "", false},
		{"noarch", "", false},
		{"rhel", "", false},
		{"dnf-updates", "", false},
		{"", "", false},
	}
	for _, tt := range tests {
		name, ok := advisoryPackageName(tt.token)
		if ok != tt.wantOK || name != tt.wantName {
			t.Errorf("advisoryPackageName(%q) = (%q, %v), want (%q, %v)", tt.token, name, ok, tt.wantName, tt.wantOK)
		}
	}
}

func TestExtractCveIds(t *testing.T) {
	tests := []struct {
		name  string
		input string
		want  []string
	}{
		{
			name:  "multiple CVEs",
			input: "CVE-2024-12345 and CVE-2023-0001 mentioned; CVE-2024-12345 again",
			want:  []string{"CVE-2024-12345", "CVE-2023-0001"},
		},
		{
			name:  "no CVEs",
			input: "No CVE references here",
			want:  nil,
		},
		{
			name:  "cve embedded in text",
			input: "Fixes issue CVE-2024-999 in the updateinfo description section.",
			want:  []string{"CVE-2024-999"},
		},
	}
	for _, tt := range tests {
		t.Run(tt.name, func(t *testing.T) {
			got := extractCveIds(tt.input)
			if len(got) != len(tt.want) {
				t.Fatalf("want %v, got %v", tt.want, got)
			}
			for i := range got {
				if got[i] != tt.want[i] {
					t.Errorf("want %v, got %v", tt.want, got)
				}
			}
		})
	}
}