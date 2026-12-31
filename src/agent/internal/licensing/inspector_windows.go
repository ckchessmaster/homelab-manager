//go:build windows

package licensing

import (
	"context"
	"os/exec"
	"time"
)

type windowsInspector struct {
	powerShellPath string
}

func newPlatformInspector() Inspector {
	path := "powershell.exe"
	if p, err := exec.LookPath("powershell.exe"); err == nil {
		path = p
	} else if p, err := exec.LookPath("pwsh.exe"); err == nil {
		path = p
	}
	return &windowsInspector{powerShellPath: path}
}

type winLicenseRaw struct {
	Name               string      `json:"Name"`
	Description        string      `json:"Description"`
	LicenseStatus      interface{} `json:"LicenseStatus"`
	GracePeriodMinutes interface{} `json:"GracePeriodMinutes"`
	PartialProductKey  string      `json:"PartialProductKey"`
	RearmsRemaining    interface{} `json:"RearmsRemaining"`
	RearmsError        string      `json:"RearmsError,omitempty"`
	Error              string      `json:"Error,omitempty"`
}

func (wi *windowsInspector) Inspect(ctx context.Context) (*WindowsLicenseSummary, error) {
	cmdCtx, cancel := context.WithTimeout(ctx, 30*time.Second)
	defer cancel()

	// Rearm-count lookup is deliberately isolated from the rest of the probe: a
	// failed SoftwareLicensingService query must NOT discard license expiration
	// data, and must NOT silently report 0 rearms (which the backend would then
	// treat as "verified exhausted" and hard-block a legitimate rearm).
	psScript := `$ErrorActionPreference = 'Stop'

$serviceError = $null
$rearms = $null
$prod = $null

try {
    $service = Get-CimInstance -ClassName SoftwareLicensingService -ErrorAction Stop
    if ($null -ne $service -and $null -ne $service.RemainingWindowsReArmCount) {
        $rearms = [int]$service.RemainingWindowsReArmCount
    }
} catch {
    $serviceError = "SoftwareLicensingService query failed: $($_.Exception.Message)"
}

try {
    $prod = Get-CimInstance -ClassName SoftwareLicensingProduct -Filter "PartialProductKey IS NOT NULL and Name LIKE 'Windows%'" -ErrorAction Stop | Select-Object -First 1
    if (-not $prod) {
        $prod = Get-CimInstance -ClassName SoftwareLicensingProduct -Filter "PartialProductKey IS NOT NULL" -ErrorAction Stop | Select-Object -First 1
    }
} catch {
    if ($null -eq $serviceError) { $serviceError = "SoftwareLicensingProduct query failed: $($_.Exception.Message)" }
}

# Read-only CIM fallback on the product row, used ONLY when the service-level
# count came back null. Never scrape slmgr.vbs text.
if ($null -eq $rearms -and $null -ne $prod) {
    if ($null -ne $prod.RemainingSkuReArmCount) {
        $rearms = [int]$prod.RemainingSkuReArmCount
    } elseif ($null -ne $prod.RemainingAppReArmCount) {
        $rearms = [int]$prod.RemainingAppReArmCount
    }
}

$rearmsError = $null
if ($null -eq $rearms) {
    if ($serviceError) { $rearmsError = $serviceError }
    else { $rearmsError = "RemainingWindowsReArmCount and product rearm properties were null" }
}

if (-not $prod) {
    [PSCustomObject]@{
        Name = "Windows Operating System"
        Description = ""
        LicenseStatus = 0
        GracePeriodMinutes = 0
        PartialProductKey = ""
        RearmsRemaining = $rearms
        RearmsError = $rearmsError
    } | ConvertTo-Json -Compress
    return
}

[PSCustomObject]@{
    Name = $prod.Name
    Description = $prod.Description
    LicenseStatus = $prod.LicenseStatus
    GracePeriodMinutes = $prod.GracePeriodRemaining
    PartialProductKey = $prod.PartialProductKey
    RearmsRemaining = $rearms
    RearmsError = $rearmsError
} | ConvertTo-Json -Compress`

	cmd := exec.CommandContext(cmdCtx, wi.powerShellPath, "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", psScript)
	out, err := cmd.Output()
	if err != nil {
		return &WindowsLicenseSummary{
			CollectedAt: time.Now().UTC().Format(time.RFC3339),
			Error:       err.Error(),
		}, nil
	}

	return parseWindowsLicenseJson(out, time.Now().UTC())
}
