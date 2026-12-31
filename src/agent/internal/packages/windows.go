package packages

import (
	"context"
	"encoding/json"
	"fmt"
	"log"
	"os/exec"
	"strings"
	"time"
)

type WindowsUpdateInspector struct {
	powerShellPath string
}

func NewWindowsUpdateInspector() *WindowsUpdateInspector {
	path := "powershell.exe"
	if p, err := exec.LookPath("powershell.exe"); err == nil {
		path = p
	} else if p, err := exec.LookPath("pwsh.exe"); err == nil {
		path = p
	} else if p, err := exec.LookPath("pwsh"); err == nil {
		path = p
	}
	return &WindowsUpdateInspector{powerShellPath: path}
}

func (w *WindowsUpdateInspector) Name() string {
	return "windows_update"
}

type windowsUpdateResult struct {
	Total     int               `json:"total"`
	Security  int               `json:"security"`
	OsVersion string            `json:"osVersion,omitempty"`
	Updates   windowsUpdateList `json:"updates,omitempty"`
	Error     string            `json:"error,omitempty"`
}

type windowsUpdateItem struct {
	Title      string   `json:"title"`
	Severity   string   `json:"severity"`
	KB         string   `json:"kb"`
	CVEs       []string `json:"cve"`
	IsSecurity bool     `json:"isSecurity"`
	UpdateID   string   `json:"updateId,omitempty"`
}

// windowsUpdateList tolerates PowerShell's ConvertTo-Json collapsing a
// single-element array into a bare object.
type windowsUpdateList []windowsUpdateItem

func (l *windowsUpdateList) UnmarshalJSON(data []byte) error {
	var arr []windowsUpdateItem
	if err := json.Unmarshal(data, &arr); err == nil {
		*l = arr
		return nil
	}
	var one windowsUpdateItem
	if err := json.Unmarshal(data, &one); err != nil {
		return fmt.Errorf("updates field is neither an array nor an object: %w", err)
	}
	*l = windowsUpdateList{one}
	return nil
}

// windowsExtendedScript emits totals plus per-update detail (title, severity,
// KB ids, CVE ids, security flag) capped at 200 entries with security updates
// first. OsVersion comes from the registry Display Version when available.
const windowsExtendedScript = `$ErrorActionPreference = 'Stop'
try {
    $session = New-Object -ComObject Microsoft.Update.Session
    $searcher = $session.CreateUpdateSearcher()
    $res = $searcher.Search("IsInstalled=0 and Type='Software' and IsHidden=0")
    $total = $res.Updates.Count
    $sec = 0
    $updates = New-Object System.Collections.ArrayList
    foreach ($u in $res.Updates) {
        $isSec = $false
        if ($u.MsrcSeverity -and $u.MsrcSeverity -ne "") {
            $isSec = $true
        } else {
            foreach ($cat in $u.Categories) {
                if ($cat.Name -like "*Security*" -or $cat.Name -like "*Critical*") {
                    $isSec = $true
                    break
                }
            }
        }
        if ($isSec) { $sec++ }
        $kb = ""
        if ($u.KBArticleIDs) { $kb = (@($u.KBArticleIDs) -join ";") }
        $cves = @()
        if ($u.CveIDs) {
            foreach ($c in ((@($u.CveIDs) -join ",") -split ",")) {
                $t = "$c".Trim()
                if ($t) { $cves += $t }
            }
        }
        [void]$updates.Add([PSCustomObject]@{
            title = "$($u.Title)"
            severity = "$($u.MsrcSeverity)"
            kb = $kb
            cve = $cves
            isSecurity = $isSec
            updateId = "$($u.UpdateID)"
        })
    }
    $secList = @($updates | Where-Object { $_.isSecurity })
    $nonSecList = @($updates | Where-Object { -not $_.isSecurity })
    $capped = @(($secList + $nonSecList) | Select-Object -First 200)
    $osVersion = ""
    try {
        $reg = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion' -ErrorAction SilentlyContinue
        if ($reg -and $reg.DisplayVersion) { $osVersion = "$($reg.DisplayVersion)" }
    } catch { }
    [PSCustomObject]@{ total = $total; security = $sec; osVersion = $osVersion; updates = $capped } | ConvertTo-Json -Depth 5 -Compress
} catch {
    [PSCustomObject]@{ total = 0; security = 0; error = $_.Exception.Message } | ConvertTo-Json -Compress
}`

// windowsLegacyScript is the original counts-only script, kept as a fallback
// when the extended script cannot run.
const windowsLegacyScript = `$ErrorActionPreference = 'Stop'
try {
    $session = New-Object -ComObject Microsoft.Update.Session
    $searcher = $session.CreateUpdateSearcher()
    $res = $searcher.Search("IsInstalled=0 and Type='Software' and IsHidden=0")
    $total = $res.Updates.Count
    $sec = 0
    foreach ($u in $res.Updates) {
        $isSec = $false
        if ($u.MsrcSeverity -and $u.MsrcSeverity -ne "") {
            $isSec = $true
        } else {
            foreach ($cat in $u.Categories) {
                if ($cat.Name -like "*Security*" -or $cat.Name -like "*Critical*") {
                    $isSec = $true
                    break
                }
            }
        }
        if ($isSec) { $sec++ }
    }
    [PSCustomObject]@{ total = $total; security = $sec } | ConvertTo-Json -Compress
} catch {
    [PSCustomObject]@{ total = 0; security = 0; error = $_.Exception.Message } | ConvertTo-Json -Compress
}`

func (w *WindowsUpdateInspector) Inspect(ctx context.Context) (*PackageSummary, error) {
	cmdCtx, cancel := context.WithTimeout(ctx, 45*time.Second)
	defer cancel()

	out, err := w.runPowerShell(cmdCtx, windowsExtendedScript)
	if err != nil || out == nil {
		log.Printf("[Agent] Windows update inspection PowerShell execution returned: %v", err)
		// Fall back to the legacy counts-only script so behavior degrades
		// gracefully instead of losing package data entirely.
		out, err = w.runPowerShell(cmdCtx, windowsLegacyScript)
		if err != nil || out == nil {
			return &PackageSummary{
				PackageManager:  "windows_update",
				UpgradableCount: 0,
				SecurityCount:   0,
			}, nil
		}
	}

	summary, perr := parseWindowsUpdateJson(out)
	if perr != nil {
		log.Printf("[Agent] Windows update parse warning: %v", perr)
	}
	return summary, nil
}

func (w *WindowsUpdateInspector) runPowerShell(ctx context.Context, script string) ([]byte, error) {
	cmd := exec.CommandContext(ctx, w.powerShellPath, "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script)
	return cmd.Output()
}

func parseWindowsUpdateJson(raw []byte) (*PackageSummary, error) {
	trimmed := strings.TrimSpace(string(raw))
	if trimmed == "" {
		return &PackageSummary{
			PackageManager:  "windows_update",
			UpgradableCount: 0,
			SecurityCount:   0,
		}, nil
	}

	var res windowsUpdateResult
	if err := json.Unmarshal([]byte(trimmed), &res); err != nil {
		log.Printf("[Agent] Failed to parse Windows update output: %v (output: %s)", err, trimmed)
		return &PackageSummary{
			PackageManager:  "windows_update",
			UpgradableCount: 0,
			SecurityCount:   0,
		}, nil
	}

	if res.Error != "" {
		log.Printf("[Agent] Windows Update inspection warning: %s", res.Error)
	}

	summary := &PackageSummary{
		PackageManager:  "windows_update",
		UpgradableCount: res.Total,
		SecurityCount:   res.Security,
		OsDistro:        "windows",
		OsVersion:       res.OsVersion,
	}

	if len(res.Updates) > 0 {
		refs := make([]SecurityPackageRef, 0, len(res.Updates))
		for _, u := range res.Updates {
			ref := SecurityPackageRef{
				Name:       u.Title,
				IsSecurity: u.IsSecurity,
				Severity:   normalizeSeverity(u.Severity),
				CveIds:     u.CVEs,
				Title:      u.Title,
			}
			if u.KB != "" {
				// AdvisoryId = first KB article id (semicolon-separated list).
				kbFields := strings.Split(u.KB, ";")
				for _, kb := range kbFields {
					if strings.TrimSpace(kb) != "" {
						ref.AdvisoryId = strings.TrimSpace(kb)
						break
					}
				}
			}
			refs = append(refs, ref)
		}
		summary.SecurityPackages = orderAndCapPackages(refs, maxSecurityPackages)
	}

	return summary, nil
}
