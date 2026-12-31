package licensing

import (
	"strings"
	"testing"
	"time"
)

func TestParseWindowsLicenseJson_EvaluationExpiringSoon(t *testing.T) {
	raw := `{
		"Name": "Windows(R), ServerStandardEval edition",
		"Description": "Windows Operating System, TIMEBASED_EVAL channel",
		"LicenseStatus": 2,
		"GracePeriodMinutes": 14400,
		"PartialProductKey": "ABCDE",
		"RearmsRemaining": 3
	}`

	now := time.Date(2026, 10, 12, 12, 0, 0, 0, time.UTC)
	res, err := parseWindowsLicenseJson([]byte(raw), now)
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}

	if !res.IsEvaluation {
		t.Errorf("expected IsEvaluation=true, got false")
	}
	if res.DaysRemaining != 10 {
		t.Errorf("expected 10 days remaining, got %d", res.DaysRemaining)
	}
	if !res.IsExpiringSoon {
		t.Errorf("expected IsExpiringSoon=true, got false")
	}
	if res.IsCritical {
		t.Errorf("expected IsCritical=false, got true")
	}
	if res.RearmsRemaining == nil {
		t.Fatalf("expected 3 rearms, got nil")
	}
	if *res.RearmsRemaining != 3 {
		t.Errorf("expected 3 rearms, got %d", *res.RearmsRemaining)
	}
	if res.PartialProductKey != "ABCDE" {
		t.Errorf("expected ABCDE, got %s", res.PartialProductKey)
	}
}

func TestParseWindowsLicenseJson_Critical(t *testing.T) {
	// 2 days remaining -> 2880 minutes
	raw := `{
		"Name": "Windows(R), ServerDatacenterEval edition",
		"Description": "Windows Operating System, TIMEBASED_EVAL channel",
		"LicenseStatus": 2,
		"GracePeriodMinutes": 2880,
		"PartialProductKey": "WXYZ9",
		"RearmsRemaining": 1
	}`

	now := time.Date(2026, 10, 12, 12, 0, 0, 0, time.UTC)
	res, err := parseWindowsLicenseJson([]byte(raw), now)
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}

	if !res.IsExpiringSoon {
		t.Errorf("expected IsExpiringSoon=true, got false")
	}
	if !res.IsCritical {
		t.Errorf("expected IsCritical=true, got false")
	}
}

// A verified 0 rearms far from expiry (the WIN-TITA-SERVER shape: 102 days left,
// 0 rearms) is NOT critical — the eval license is healthy and only the rearm
// budget is spent. Flagging it critical was the false alarm this change fixes.
func TestParseWindowsLicenseJson_ZeroRearmsFarFromExpiry(t *testing.T) {
	// 102 days -> 146880 minutes
	raw := `{
		"Name": "Windows(R), ServerStandardEval edition",
		"Description": "Windows Operating System, TIMEBASED_EVAL channel",
		"LicenseStatus": 2,
		"GracePeriodMinutes": 146880,
		"PartialProductKey": "ABCDE",
		"RearmsRemaining": 0
	}`

	now := time.Date(2026, 10, 12, 12, 0, 0, 0, time.UTC)
	res, err := parseWindowsLicenseJson([]byte(raw), now)
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}

	if res.DaysRemaining != 102 {
		t.Errorf("expected 102 days remaining, got %d", res.DaysRemaining)
	}
	if res.IsCritical {
		t.Errorf("expected IsCritical=false for an eval host 102d from expiry with 0 rearms, got true")
	}
	if res.IsExpiringSoon {
		t.Errorf("expected IsExpiringSoon=false, got true")
	}
	if res.RearmsRemaining == nil {
		t.Fatalf("expected a verified 0 rearms, got nil (unknown)")
	}
	if *res.RearmsRemaining != 0 {
		t.Errorf("expected 0 rearms, got %d", *res.RearmsRemaining)
	}
	if res.Error != "" {
		t.Errorf("expected no error for a verified rearm count, got %q", res.Error)
	}
}

// A verified 0 rearms WITHIN 14 days of expiry is critical: the grace period will
// run out with no rearm budget left to reset it.
func TestParseWindowsLicenseJson_ZeroRearmsNearExpiry(t *testing.T) {
	// 10 days -> 14400 minutes
	raw := `{
		"Name": "Windows(R), ServerStandardEval edition",
		"Description": "Windows Operating System, TIMEBASED_EVAL channel",
		"LicenseStatus": 2,
		"GracePeriodMinutes": 14400,
		"PartialProductKey": "ABCDE",
		"RearmsRemaining": 0
	}`

	now := time.Date(2026, 10, 12, 12, 0, 0, 0, time.UTC)
	res, err := parseWindowsLicenseJson([]byte(raw), now)
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}

	if !res.IsCritical {
		t.Errorf("expected IsCritical=true for an eval host 10d from expiry with 0 rearms, got false")
	}
	if !res.IsExpiringSoon {
		t.Errorf("expected IsExpiringSoon=true, got false")
	}
}

// An unknown rearm count (CIM returned null / the query failed) must be reported as
// nil + an error, and must NOT be treated as a verified 0.
func TestParseWindowsLicenseJson_UnknownRearms(t *testing.T) {
	raw := `{
		"Name": "Windows(R), ServerStandardEval edition",
		"Description": "Windows Operating System, TIMEBASED_EVAL channel",
		"LicenseStatus": 2,
		"GracePeriodMinutes": 146880,
		"PartialProductKey": "ABCDE",
		"RearmsRemaining": null
	}`

	now := time.Date(2026, 10, 12, 12, 0, 0, 0, time.UTC)
	res, err := parseWindowsLicenseJson([]byte(raw), now)
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}

	if res.RearmsRemaining != nil {
		t.Errorf("expected nil rearms (unknown), got %d", *res.RearmsRemaining)
	}
	if res.Error == "" {
		t.Errorf("expected a non-empty error explaining the missing rearm count")
	}
	if res.IsCritical {
		t.Errorf("expected IsCritical=false when the rearm count is unknown and 102d remain, got true")
	}
	// Expiration data must survive a rearm-only lookup failure.
	if res.DaysRemaining != 102 {
		t.Errorf("expected 102 days remaining preserved, got %d", res.DaysRemaining)
	}
}

// A RearmsError from the agent is surfaced verbatim while the expiration facts
// are still reported.
func TestParseWindowsLicenseJson_RearmsErrorSurfaced(t *testing.T) {
	raw := `{
		"Name": "Windows(R), ServerStandardEval edition",
		"Description": "Windows Operating System, TIMEBASED_EVAL channel",
		"LicenseStatus": 2,
		"GracePeriodMinutes": 14400,
		"PartialProductKey": "ABCDE",
		"RearmsError": "SoftwareLicensingService query failed: Access is denied."
	}`

	now := time.Date(2026, 10, 12, 12, 0, 0, 0, time.UTC)
	res, err := parseWindowsLicenseJson([]byte(raw), now)
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}

	if res.RearmsRemaining != nil {
		t.Errorf("expected nil rearms, got %d", *res.RearmsRemaining)
	}
	if res.Error == "" {
		t.Fatalf("expected the CIM error to be surfaced")
	}
	if !strings.Contains(res.Error, "SoftwareLicensingService") {
		t.Errorf("expected the surfaced error to name the failing CIM class, got %q", res.Error)
	}
	if res.DaysRemaining != 10 {
		t.Errorf("expected DaysRemaining=10 preserved, got %d", res.DaysRemaining)
	}
}

// A permanently licensed (Retail/MAK) host with 0 rearms is healthy: the rearm
// budget only applies to evaluation licenses.
func TestParseWindowsLicenseJson_PermanentZeroRearmsNotCritical(t *testing.T) {
	raw := `{
		"Name": "Windows(R), ServerStandard edition",
		"Description": "Windows Operating System, RETAIL channel",
		"LicenseStatus": 1,
		"GracePeriodMinutes": 0,
		"PartialProductKey": "FINAL",
		"RearmsRemaining": 0
	}`

	now := time.Date(2026, 10, 12, 12, 0, 0, 0, time.UTC)
	res, err := parseWindowsLicenseJson([]byte(raw), now)
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}

	if res.IsEvaluation {
		t.Errorf("expected IsEvaluation=false, got true")
	}
	if res.IsExpiringSoon || res.IsCritical {
		t.Errorf("expected not expiring soon / not critical for a permanent host with 0 rearms, got isExpiringSoon=%v, isCritical=%v",
			res.IsExpiringSoon, res.IsCritical)
	}
	if res.RearmsRemaining == nil || *res.RearmsRemaining != 0 {
		t.Errorf("expected a verified 0 rearms, got %v", res.RearmsRemaining)
	}
}

// An evaluation license whose grace period has fully run out (GracePeriodMinutes 0,
// therefore 0 days left) is EXPIRED and must alert. Gating the thresholds on
// graceMinutes > 0 used to silence exactly this case and render a dead eval license
// as a neutral badge.
func TestParseWindowsLicenseJson_ExpiredEvaluationNotSilencedByZeroGrace(t *testing.T) {
	raw := `{
		"Name": "Windows(R), ServerStandardEval edition",
		"Description": "Windows Operating System, TIMEBASED_EVAL channel",
		"LicenseStatus": 2,
		"GracePeriodMinutes": 0,
		"PartialProductKey": "ABCDE",
		"RearmsRemaining": 3
	}`

	now := time.Date(2026, 10, 12, 12, 0, 0, 0, time.UTC)
	res, err := parseWindowsLicenseJson([]byte(raw), now)
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}

	if res.DaysRemaining != 0 {
		t.Errorf("expected 0 days remaining, got %d", res.DaysRemaining)
	}
	if !res.IsEvaluation {
		t.Errorf("expected IsEvaluation=true, got false")
	}
	if !res.IsCritical {
		t.Errorf("expected IsCritical=true for an expired evaluation license, got false")
	}
	if !res.IsExpiringSoon {
		t.Errorf("expected IsExpiringSoon=true for an expired evaluation license, got false")
	}
}

// The same zero-grace shape on a PERMANENTLY licensed host stays quiet: the rearm
// budget and eval grace only apply to evaluation licenses.
func TestParseWindowsLicenseJson_PermanentZeroGraceStaysNeutral(t *testing.T) {
	raw := `{
		"Name": "Windows(R), ServerStandard edition",
		"Description": "Windows Operating System, RETAIL channel",
		"LicenseStatus": 1,
		"GracePeriodMinutes": 0,
		"PartialProductKey": "FINAL",
		"RearmsRemaining": 0
	}`

	now := time.Date(2026, 10, 12, 12, 0, 0, 0, time.UTC)
	res, err := parseWindowsLicenseJson([]byte(raw), now)
	if err != nil {
		t.Fatalf("unexpected error: %v", err)
	}

	if res.IsExpiringSoon || res.IsCritical {
		t.Errorf("expected a permanent host with 0 grace to stay neutral, got isExpiringSoon=%v, isCritical=%v",
			res.IsExpiringSoon, res.IsCritical)
	}
}
