package packages

import (
	"encoding/json"
	"fmt"
	"strings"
	"testing"
)

func TestParseAptUpgradeSimulation(t *testing.T) {
	fixture := `Reading package lists...
Building dependency tree...
Reading state information...
Calculating upgrade...
Inst openssl [3.0.13-0ubuntu3.5] (3.0.13-0ubuntu3.6 Ubuntu:24.04/noble-security [amd64])
Inst curl [8.5.0-2ubuntu10.1] (8.5.0-2ubuntu10.2 Ubuntu:24.04/noble-updates [amd64])
Inst foo [new] (2.0-1 Ubuntu:24.04/noble [amd64])
Inst plainpkg 1.4-2
Conf openssl (3.0.13-0ubuntu3.6 Ubuntu:24.04/noble-security [amd64])
`

	summary := parseAptUpgradeSimulation(fixture)

	if summary.PackageManager != "apt" {
		t.Errorf("expected packageManager 'apt', got %q", summary.PackageManager)
	}
	if summary.UpgradableCount != 4 {
		t.Errorf("expected upgradableCount 4, got %d", summary.UpgradableCount)
	}
	if summary.SecurityCount != 1 {
		t.Errorf("expected securityCount 1, got %d", summary.SecurityCount)
	}
	if len(summary.SecurityPackages) != 4 {
		t.Fatalf("expected 4 package refs, got %d", len(summary.SecurityPackages))
	}

	byName := map[string]SecurityPackageRef{}
	for _, r := range summary.SecurityPackages {
		byName[r.Name] = r
	}

	ossl, ok := byName["openssl"]
	if !ok {
		t.Fatal("expected openssl entry")
	}
	if !ossl.IsSecurity {
		t.Error("openssl should be flagged as security update (noble-security origin)")
	}
	if ossl.InstalledVersion != "3.0.13-0ubuntu3.5" {
		t.Errorf("openssl installed version mismatch: %q", ossl.InstalledVersion)
	}
	if ossl.CandidateVersion != "3.0.13-0ubuntu3.6" {
		t.Errorf("openssl candidate version mismatch: %q", ossl.CandidateVersion)
	}

	curl, ok := byName["curl"]
	if !ok {
		t.Fatal("expected curl entry")
	}
	if curl.IsSecurity {
		t.Error("curl (noble-updates) should not be flagged as security update")
	}
	if curl.InstalledVersion != "8.5.0-2ubuntu10.1" || curl.CandidateVersion != "8.5.0-2ubuntu10.2" {
		t.Errorf("curl versions mismatch: installed=%q candidate=%q", curl.InstalledVersion, curl.CandidateVersion)
	}

	foo, ok := byName["foo"]
	if !ok {
		t.Fatal("expected foo entry")
	}
	if foo.InstalledVersion != "" {
		t.Errorf("[new] variant should have empty installedVersion, got %q", foo.InstalledVersion)
	}
	if foo.CandidateVersion != "2.0-1" {
		t.Errorf("[new] variant candidate should come from parenthesised group, got %q", foo.CandidateVersion)
	}

	plain, ok := byName["plainpkg"]
	if !ok {
		t.Fatal("expected plainpkg entry")
	}
	if plain.InstalledVersion != "1.4-2" {
		t.Errorf("plain Inst pkg ver form: expected installed 1.4-2, got %q", plain.InstalledVersion)
	}
}

func TestParseAptUpgradeSimulation_USNAdvisory(t *testing.T) {
	fixture := `Inst libxml2 [2.9.14+dfsg-1.3ubuntu3] (2.9.14+dfsg-1.3ubuntu3.1 Ubuntu:22.04/jammy-security [amd64]) USN-6633-1
`
	summary := parseAptUpgradeSimulation(fixture)
	if len(summary.SecurityPackages) != 1 {
		t.Fatalf("expected 1 ref, got %d", len(summary.SecurityPackages))
	}
	if summary.SecurityPackages[0].AdvisoryId != "USN-6633-1" {
		t.Errorf("expected AdvisoryId USN-6633-1, got %q", summary.SecurityPackages[0].AdvisoryId)
	}
}

func TestParseAptUpgradeSimulation_NoUpdates(t *testing.T) {
	fixture := `Reading package lists...
Building dependency tree...
0 upgraded, 0 newly installed, 0 to remove and 0 not upgraded.
`
	summary := parseAptUpgradeSimulation(fixture)
	if summary.UpgradableCount != 0 || summary.SecurityCount != 0 {
		t.Errorf("expected zero counts, got upgradable=%d security=%d", summary.UpgradableCount, summary.SecurityCount)
	}
	if len(summary.SecurityPackages) != 0 {
		t.Errorf("expected no package refs, got %d", len(summary.SecurityPackages))
	}
}

func TestParseAptUpgradeSimulation_CapAt200(t *testing.T) {
	var b strings.Builder
	for i := 0; i < 250; i++ {
		sec := ""
		if i < 10 {
			sec = " Ubuntu:24.04/noble-security [amd64]"
		}
		fmt.Fprintf(&b, "Inst pkg%03d [1.0-%d] (1.1-%d Ubuntu:24.04/noble%s [amd64])\n", i, i, i, sec)
	}
	summary := parseAptUpgradeSimulation(b.String())
	if summary.UpgradableCount != 250 {
		t.Errorf("expected upgradableCount 250, got %d", summary.UpgradableCount)
	}
	if len(summary.SecurityPackages) != maxSecurityPackages {
		t.Errorf("expected capped list of %d, got %d", maxSecurityPackages, len(summary.SecurityPackages))
	}
	// Security entries must be prioritized to the front.
	if !summary.SecurityPackages[0].IsSecurity {
		t.Error("expected security packages first after ordering")
	}
	if summary.SecurityPackages[9].IsSecurity != true || summary.SecurityPackages[10].IsSecurity != false {
		t.Error("expected exactly the 10 security entries at the front")
	}
}

func TestParseAptListUpgradable(t *testing.T) {
	fixture := `Listing...
openssl/noble-updates 3.0.13-0ubuntu3.6 amd64 [upgradable from: 3.0.13-0ubuntu3.5]
curl/noble-security 8.5.0-2ubuntu10.2 amd64 [upgradable from: 8.5.0-2ubuntu10.1]
zlib1g/noble 1:1.3-1ubuntu2 amd64 [upgradable from: 1:1.3-1ubuntu1]

`
	summary := parseAptListUpgradable(fixture)

	if summary.UpgradableCount != 3 {
		t.Errorf("expected upgradableCount 3, got %d", summary.UpgradableCount)
	}
	if summary.SecurityCount != 1 {
		t.Errorf("expected securityCount 1, got %d", summary.SecurityCount)
	}
	if len(summary.SecurityPackages) != 3 {
		t.Fatalf("expected 3 refs, got %d", len(summary.SecurityPackages))
	}

	byName := map[string]SecurityPackageRef{}
	for _, r := range summary.SecurityPackages {
		byName[r.Name] = r
	}

	ossl, ok := byName["openssl"]
	if !ok {
		t.Fatal("expected openssl entry")
	}
	if ossl.CandidateVersion != "3.0.13-0ubuntu3.6" {
		t.Errorf("openssl candidate mismatch: %q", ossl.CandidateVersion)
	}
	if ossl.InstalledVersion != "3.0.13-0ubuntu3.5" {
		t.Errorf("openssl installed mismatch: %q", ossl.InstalledVersion)
	}

	curl, ok := byName["curl"]
	if !ok {
		t.Fatal("expected curl entry")
	}
	if !curl.IsSecurity {
		t.Error("curl should be flagged security (noble-security)")
	}

	zlib, ok := byName["zlib1g"]
	if !ok {
		t.Fatal("expected zlib1g entry")
	}
	if zlib.InstalledVersion != "1:1.3-1ubuntu1" {
		t.Errorf("zlib1g installed mismatch: %q", zlib.InstalledVersion)
	}
}

func TestPackageSummaryJSONContract(t *testing.T) {
	summary := &PackageSummary{
		PackageManager:  "apt",
		UpgradableCount: 2,
		SecurityCount:   1,
		OsDistro:        "ubuntu",
		OsVersion:       "24.04",
		OsCodename:      "noble",
		SecurityPackages: []SecurityPackageRef{
			{
				Name:             "openssl",
				InstalledVersion: "3.0.13-0ubuntu3.5",
				CandidateVersion: "3.0.13-0ubuntu3.6",
				IsSecurity:       true,
				Severity:         "Important",
				AdvisoryId:       "USN-6633-1",
				CveIds:           []string{"CVE-2024-1234"},
				Title:            "openssl security update",
			},
		},
	}

	data, err := json.Marshal(summary)
	if err != nil {
		t.Fatalf("marshal failed: %v", err)
	}
	var raw map[string]any
	if err := json.Unmarshal(data, &raw); err != nil {
		t.Fatalf("unmarshal failed: %v", err)
	}

	for _, key := range []string{"packageManager", "upgradableCount", "securityCount", "osDistro", "osVersion", "osCodename", "securityPackages"} {
		if _, ok := raw[key]; !ok {
			t.Errorf("expected JSON key %q in payload: %s", key, data)
		}
	}

	pkgs := raw["securityPackages"].([]any)
	if len(pkgs) != 1 {
		t.Fatalf("expected 1 package entry, got %d", len(pkgs))
	}
	entry := pkgs[0].(map[string]any)
	for _, key := range []string{"name", "installedVersion", "candidateVersion", "isSecurity", "severity", "advisoryId", "cveIds", "title"} {
		if _, ok := entry[key]; !ok {
			t.Errorf("expected package entry key %q in payload: %s", key, data)
		}
	}
}

func TestParseOsRelease(t *testing.T) {
	tests := []struct {
		name            string
		content         string
		wantID          string
		wantVersion     string
		wantCodename    string
	}{
		{
			name:         "ubuntu noble",
			content:      "PRETTY_NAME=\"Ubuntu 24.04.1 LTS\"\nID=ubuntu\nID_LIKE=debian\nVERSION_ID=\"24.04\"\nVERSION_CODENAME=noble\n",
			wantID:       "ubuntu",
			wantVersion:  "24.04",
			wantCodename: "noble",
		},
		{
			name:         "debian bookworm",
			content:      "PRETTY_NAME=\"Debian GNU/Linux 12 (bookworm)\"\nID=debian\nVERSION_ID=\"12\"\nVERSION_CODENAME=bookworm\n",
			wantID:       "debian",
			wantVersion:  "12",
			wantCodename: "bookworm",
		},
		{
			name:         "fedora",
			content:      "NAME=\"Fedora Linux\"\nID=fedora\nVERSION_ID=39\nVERSION=\"39 (Container Image)\"\n",
			wantID:       "fedora",
			wantVersion:  "39",
			wantCodename: "",
		},
		{
			name:         "rhel",
			content:      "NAME=\"Red Hat Enterprise Linux\"\nID=\"rhel\"\nVERSION_ID=\"9.3\"\n",
			wantID:       "rhel",
			wantVersion:  "9.3",
			wantCodename: "",
		},
		{
			name:        "empty",
			content:     "",
			wantID:      "",
			wantVersion: "",
		},
	}

	for _, tt := range tests {
		t.Run(tt.name, func(t *testing.T) {
			id, version, codename := parseOsRelease(tt.content)
			if id != tt.wantID {
				t.Errorf("id: want %q, got %q", tt.wantID, id)
			}
			if version != tt.wantVersion {
				t.Errorf("version: want %q, got %q", tt.wantVersion, version)
			}
			if codename != tt.wantCodename {
				t.Errorf("codename: want %q, got %q", tt.wantCodename, codename)
			}
		})
	}
}