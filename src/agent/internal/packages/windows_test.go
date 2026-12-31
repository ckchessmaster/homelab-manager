package packages

import (
	"fmt"
	"strings"
	"testing"
)

func TestParseWindowsUpdateJson_Success(t *testing.T) {
	jsonPayload := `{"total":5,"security":2}`
	summary, err := parseWindowsUpdateJson([]byte(jsonPayload))
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}

	if summary.PackageManager != "windows_update" {
		t.Errorf("expected packageManager to be 'windows_update', got '%s'", summary.PackageManager)
	}
	if summary.UpgradableCount != 5 {
		t.Errorf("expected UpgradableCount to be 5, got %d", summary.UpgradableCount)
	}
	if summary.SecurityCount != 2 {
		t.Errorf("expected SecurityCount to be 2, got %d", summary.SecurityCount)
	}
	if summary.OsDistro != "windows" {
		t.Errorf("expected OsDistro 'windows', got '%s'", summary.OsDistro)
	}
}

func TestParseWindowsUpdateJson_WithError(t *testing.T) {
	jsonPayload := `{"total":0,"security":0,"error":"The service cannot be started"}`
	summary, err := parseWindowsUpdateJson([]byte(jsonPayload))
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}

	if summary.UpgradableCount != 0 || summary.SecurityCount != 0 {
		t.Errorf("expected 0 counts on error, got upgradable=%d, security=%d", summary.UpgradableCount, summary.SecurityCount)
	}
}

func TestParseWindowsUpdateJson_Empty(t *testing.T) {
	summary, err := parseWindowsUpdateJson([]byte(""))
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}

	if summary.UpgradableCount != 0 {
		t.Errorf("expected 0 count for empty output, got %d", summary.UpgradableCount)
	}
}

func TestParseWindowsUpdateJson_ExtendedShape(t *testing.T) {
	jsonPayload := `{
		"total":3,
		"security":2,
		"osVersion":"23H2",
		"updates":[
			{
				"title":"2024-01 Cumulative Update for Windows 11 (KB5034441)",
				"severity":"Critical",
				"kb":"5034441;5034442",
				"cve":["CVE-2024-21302","CVE-2024-21338"],
				"isSecurity":true,
				"updateId":"abc-def"
			},
			{
				"title":"Definition Update for Windows Defender",
				"severity":"",
				"kb":"",
				"cve":null,
				"isSecurity":false
			},
			{
				"title":"Security Update (KB5034000)",
				"severity":"Important",
				"kb":"5034000",
				"cve":[],
				"isSecurity":true
			}
		]
	}`

	summary, err := parseWindowsUpdateJson([]byte(jsonPayload))
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}

	if summary.UpgradableCount != 3 || summary.SecurityCount != 2 {
		t.Errorf("counts mismatch: upgradable=%d security=%d", summary.UpgradableCount, summary.SecurityCount)
	}
	if summary.OsDistro != "windows" {
		t.Errorf("expected OsDistro 'windows', got %q", summary.OsDistro)
	}
	if summary.OsVersion != "23H2" {
		t.Errorf("expected OsVersion '23H2', got %q", summary.OsVersion)
	}
	if len(summary.SecurityPackages) != 3 {
		t.Fatalf("expected 3 refs, got %d", len(summary.SecurityPackages))
	}

	// Security entries must be ordered first.
	if !summary.SecurityPackages[0].IsSecurity || !summary.SecurityPackages[1].IsSecurity || summary.SecurityPackages[2].IsSecurity {
		t.Error("expected security updates ordered before non-security updates")
	}

	first := summary.SecurityPackages[0]
	if first.Name != "2024-01 Cumulative Update for Windows 11 (KB5034441)" {
		t.Errorf("unexpected name: %q", first.Name)
	}
	if first.Title != first.Name {
		t.Errorf("expected Title to mirror the update title")
	}
	if first.Severity != "Critical" {
		t.Errorf("expected severity Critical, got %q", first.Severity)
	}
	if first.AdvisoryId != "5034441" {
		t.Errorf("expected AdvisoryId to be first KB id, got %q", first.AdvisoryId)
	}
	if len(first.CveIds) != 2 || first.CveIds[0] != "CVE-2024-21302" || first.CveIds[1] != "CVE-2024-21338" {
		t.Errorf("unexpected CVE ids: %v", first.CveIds)
	}
	if !first.IsSecurity {
		t.Error("expected isSecurity true")
	}

	nonSec := summary.SecurityPackages[2]
	if nonSec.IsSecurity {
		t.Error("expected last entry to be non-security")
	}
	if nonSec.Severity != "" {
		t.Errorf("expected empty severity for non-security update, got %q", nonSec.Severity)
	}
	if nonSec.AdvisoryId != "" {
		t.Errorf("expected empty AdvisoryId, got %q", nonSec.AdvisoryId)
	}
}

func TestParseWindowsUpdateJson_SingleUpdateObject(t *testing.T) {
	// PowerShell ConvertTo-Json collapses single-element arrays into objects.
	jsonPayload := `{
		"total":1,
		"security":1,
		"osVersion":"22H2",
		"updates":{
			"title":"Security Update for Windows (KB5034441)",
			"severity":"Important",
			"kb":"5034441",
			"cve":["CVE-2024-0001"],
			"isSecurity":true
		}
	}`

	summary, err := parseWindowsUpdateJson([]byte(jsonPayload))
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}
	if len(summary.SecurityPackages) != 1 {
		t.Fatalf("expected 1 ref from collapsed object, got %d", len(summary.SecurityPackages))
	}
	ref := summary.SecurityPackages[0]
	if ref.AdvisoryId != "5034441" || ref.Severity != "Important" || !ref.IsSecurity {
		t.Errorf("unexpected ref: %+v", ref)
	}
	if len(ref.CveIds) != 1 || ref.CveIds[0] != "CVE-2024-0001" {
		t.Errorf("unexpected CVE ids: %v", ref.CveIds)
	}
}

func TestParseWindowsUpdateJson_FallbackWhenUpdatesMissing(t *testing.T) {
	// Legacy shape (no updates array) must still yield counts-only summary.
	jsonPayload := `{"total":7,"security":3}`
	summary, err := parseWindowsUpdateJson([]byte(jsonPayload))
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}
	if summary.UpgradableCount != 7 || summary.SecurityCount != 3 {
		t.Errorf("expected counts 7/3, got %d/%d", summary.UpgradableCount, summary.SecurityCount)
	}
	if len(summary.SecurityPackages) != 0 {
		t.Errorf("expected no package refs for legacy shape, got %d", len(summary.SecurityPackages))
	}
}

func TestParseWindowsUpdateJson_CapAt200(t *testing.T) {
	var b strings.Builder
	b.WriteString(`{"total":250,"security":250,"osVersion":"23H2","updates":[`)
	for i := 0; i < 250; i++ {
		if i > 0 {
			b.WriteByte(',')
		}
		fmt.Fprintf(&b, `{"title":"Update %d","severity":"Critical","kb":"%d","cve":[],"isSecurity":true}`, i, 5000000+i)
	}
	b.WriteString(`]}`)

	summary, err := parseWindowsUpdateJson([]byte(b.String()))
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}
	if summary.UpgradableCount != 250 {
		t.Errorf("expected total 250, got %d", summary.UpgradableCount)
	}
	if len(summary.SecurityPackages) != maxSecurityPackages {
		t.Errorf("expected capped %d refs, got %d", maxSecurityPackages, len(summary.SecurityPackages))
	}
}

func TestParseWindowsUpdateJson_Malformed(t *testing.T) {
	summary, err := parseWindowsUpdateJson([]byte("not json at all"))
	if err != nil {
		t.Fatalf("malformed output should not error the heartbeat: %v", err)
	}
	if summary.UpgradableCount != 0 || summary.SecurityCount != 0 {
		t.Errorf("expected zero counts on malformed output, got %d/%d", summary.UpgradableCount, summary.SecurityCount)
	}
}
