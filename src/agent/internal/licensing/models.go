package licensing

type WindowsLicenseSummary struct {
	IsEvaluation       bool   `json:"isEvaluation"`
	Edition            string `json:"edition"`
	Description        string `json:"description,omitempty"`
	LicenseStatus      string `json:"licenseStatus"` // "Licensed", "OOBGrace", "OOTGrace", "NonGenuineGrace", "Notification", "ExtendedGrace", "Unlicensed", "Unknown"
	GracePeriodMinutes int64  `json:"gracePeriodMinutes"`
	DaysRemaining      int    `json:"daysRemaining"`
	HoursRemaining     int    `json:"hoursRemaining"`
	ExpirationDate     string `json:"expirationDate,omitempty"`
	// RearmsRemaining is nil when Windows CIM did not report a count (property
	// null, missing, or the SoftwareLicensingService query failed). Nil and an
	// explicit 0 mean different things: nil = unknown, 0 = verified exhausted.
	// No `omitempty`: both states must serialize unambiguously on the wire.
	RearmsRemaining    *int   `json:"rearmsRemaining"`
	PartialProductKey  string `json:"partialProductKey,omitempty"`
	IsExpiringSoon     bool   `json:"isExpiringSoon"` // evaluation + <= 14 days remaining
	IsCritical         bool   `json:"isCritical"`     // evaluation + (<= 3 days, or 0 rearms known and <= 14 days)
	CollectedAt        string `json:"collectedAt"`
	Error              string `json:"error,omitempty"`
}
