package licensing

import (
	"encoding/json"
	"fmt"
	"strconv"
	"strings"
	"time"
)

type licenseJsonRaw struct {
	Name               string      `json:"Name"`
	Description        string      `json:"Description"`
	LicenseStatus      interface{} `json:"LicenseStatus"`
	GracePeriodMinutes interface{} `json:"GracePeriodMinutes"`
	PartialProductKey  string      `json:"PartialProductKey"`
	RearmsRemaining    interface{} `json:"RearmsRemaining"`
	RearmsError        string      `json:"RearmsError,omitempty"`
	Error              string      `json:"Error,omitempty"`
}

func parseWindowsLicenseJson(raw []byte, now time.Time) (*WindowsLicenseSummary, error) {
	trimmed := strings.TrimSpace(string(raw))
	if trimmed == "" {
		return &WindowsLicenseSummary{
			CollectedAt: now.Format(time.RFC3339),
			Error:       "Empty output received from PowerShell",
		}, nil
	}

	var data licenseJsonRaw
	if err := json.Unmarshal([]byte(trimmed), &data); err != nil {
		return &WindowsLicenseSummary{
			CollectedAt: now.Format(time.RFC3339),
			Error:       fmt.Sprintf("Failed to parse license JSON: %v", err),
		}, nil
	}

	if data.Error != "" {
		return &WindowsLicenseSummary{
			CollectedAt: now.Format(time.RFC3339),
			Error:       data.Error,
		}, nil
	}

	statusInt := parseInt(data.LicenseStatus)
	graceMinutes := parseInt64(data.GracePeriodMinutes)
	rearms := parseOptionalInt(data.RearmsRemaining)

	statusName := mapLicenseStatus(statusInt)
	isEval := strings.Contains(strings.ToLower(data.Name), "eval") ||
		strings.Contains(strings.ToLower(data.Description), "timebased_eval") ||
		strings.Contains(strings.ToLower(data.Description), "eval") ||
		statusInt == 2 || statusInt == 3

	days := int(graceMinutes / (60 * 24))
	hours := int(graceMinutes / 60)

	var expirationStr string
	if graceMinutes > 0 {
		expirationStr = now.Add(time.Duration(graceMinutes) * time.Minute).Format(time.RFC3339)
	}

	// nil (CIM reported nothing) is NOT the same as a verified 0: only a known 0
	// means the evaluation rearm budget is exhausted.
	rearmsKnown := rearms != nil
	rearmsZero := rearmsKnown && *rearms == 0

	// Evaluation-only thresholds. A permanently licensed host with 0 rearms is
	// healthy, and an eval host far from expiry with 0 rearms is only a warning
	// signal — neither is critical on its own.
	//
	// graceMinutes == 0 means the grace period has fully run out (days == 0), so
	// an eval license in that state is EXPIRED. The thresholds must NOT be gated
	// on graceMinutes > 0: doing so renders a genuinely expired evaluation
	// license as neutral instead of critical/expired.
	isExpired := isEval && days <= 0
	isExpiringSoon := isEval && (isExpired || (graceMinutes > 0 && days <= 14))
	isCritical := isEval && (isExpired || days <= 3 || (rearmsZero && days <= 14))

	edition := strings.TrimSpace(data.Name)
	if edition == "" {
		edition = "Windows Server"
	}

	summaryError := strings.TrimSpace(data.Error)
	if summaryError == "" && rearms == nil {
		// Expiration data is still valid; only the rearm lookup failed. Preserve
		// the collected license facts and surface the gap instead.
		if msg := strings.TrimSpace(data.RearmsError); msg != "" {
			summaryError = msg
		} else {
			summaryError = "Rearm count unavailable from CIM"
		}
	}

	return &WindowsLicenseSummary{
		IsEvaluation:       isEval,
		Edition:            edition,
		Description:        strings.TrimSpace(data.Description),
		LicenseStatus:      statusName,
		GracePeriodMinutes: graceMinutes,
		DaysRemaining:      days,
		HoursRemaining:     hours,
		ExpirationDate:     expirationStr,
		RearmsRemaining:    rearms,
		PartialProductKey:  strings.TrimSpace(data.PartialProductKey),
		IsExpiringSoon:     isExpiringSoon,
		IsCritical:         isCritical,
		CollectedAt:        now.Format(time.RFC3339),
		Error:              summaryError,
	}, nil
}

func mapLicenseStatus(status int64) string {
	switch status {
	case 0:
		return "Unlicensed"
	case 1:
		return "Licensed"
	case 2:
		return "OOBGrace"
	case 3:
		return "OOTGrace"
	case 4:
		return "NonGenuineGrace"
	case 5:
		return "Notification"
	case 6:
		return "ExtendedGrace"
	default:
		return "Unknown"
	}
}

func parseInt(v interface{}) int64 {
	switch val := v.(type) {
	case float64:
		return int64(val)
	case int:
		return int64(val)
	case int64:
		return val
	case string:
		if i, err := strconv.ParseInt(val, 10, 64); err == nil {
			return i
		}
	}
	return 0
}

func parseInt64(v interface{}) int64 {
	return parseInt(v)
}

// parseOptionalInt distinguishes an absent/unparseable value (nil, i.e. "unknown")
// from a real 0. parseInt would collapse both to 0, which the backend treats as a
// verified-exhausted rearm budget and hard-blocks a legitimate rearm attempt.
func parseOptionalInt(v interface{}) *int {
	var parsed int64
	switch val := v.(type) {
	case float64:
		parsed = int64(val)
	case int:
		parsed = int64(val)
	case int64:
		parsed = val
	case string:
		trimmed := strings.TrimSpace(val)
		if trimmed == "" {
			return nil
		}
		i, err := strconv.ParseInt(trimmed, 10, 64)
		if err != nil {
			return nil
		}
		parsed = i
	case nil:
		return nil
	default:
		return nil
	}

	result := int(parsed)
	return &result
}
