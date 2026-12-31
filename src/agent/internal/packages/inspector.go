package packages

import (
	"bufio"
	"context"
	"os"
	"os/exec"
	"runtime"
	"sort"
	"strings"
)

// maxSecurityPackages caps the number of package detail entries carried in a
// single heartbeat PackageSummary so frames stay small (contract invariant).
const maxSecurityPackages = 200

type PackageSummary struct {
	PackageManager   string               `json:"packageManager"`
	UpgradableCount  int                  `json:"upgradableCount"`
	SecurityCount    int                  `json:"securityCount"`
	OsDistro         string               `json:"osDistro,omitempty"`
	OsVersion        string               `json:"osVersion,omitempty"`
	OsCodename       string               `json:"osCodename,omitempty"`
	SecurityPackages []SecurityPackageRef `json:"securityPackages,omitempty"`
}

type SecurityPackageRef struct {
	Name             string   `json:"name"`
	InstalledVersion string   `json:"installedVersion"`
	CandidateVersion string   `json:"candidateVersion,omitempty"`
	IsSecurity       bool     `json:"isSecurity"`
	Severity         string   `json:"severity,omitempty"`
	AdvisoryId       string   `json:"advisoryId,omitempty"`
	CveIds           []string `json:"cveIds,omitempty"`
	Title            string   `json:"title,omitempty"`
}

type Inspector interface {
	Name() string
	Inspect(ctx context.Context) (*PackageSummary, error)
}

func DetectInspector() Inspector {
	if runtime.GOOS == "windows" {
		return NewWindowsUpdateInspector()
	}
	if _, err := exec.LookPath("apt-get"); err == nil {
		return NewAptInspector()
	}
	if _, err := exec.LookPath("dnf"); err == nil {
		return NewDnfInspector()
	}
	// Alpine hosts: apk provides `apk version -l '<'` for pending upgrades, so
	// they no longer fall back to the noop inspector.
	if _, err := exec.LookPath("apk"); err == nil {
		return NewApkInspector()
	}
	return &noopInspector{}
}

type noopInspector struct{}

func (n *noopInspector) Name() string {
	return "none"
}

func (n *noopInspector) Inspect(ctx context.Context) (*PackageSummary, error) {
	return &PackageSummary{
		PackageManager:  "none",
		UpgradableCount: 0,
		SecurityCount:   0,
	}, nil
}

// severityRank orders severities for the heartbeat cap: Critical > Important >
// Moderate/Low > unknown.
func severityRank(severity string) int {
	switch normalizeSeverity(severity) {
	case "Critical":
		return 4
	case "Important":
		return 3
	case "Moderate", "Low":
		return 2
	default:
		return 0
	}
}

// normalizeSeverity maps free-form severity strings (e.g. "critical",
// "Critical/Sec.") onto the canonical contract values. Unknown values are
// returned trimmed so callers may keep platform-specific labels; empty input
// yields "".
func normalizeSeverity(raw string) string {
	s := strings.TrimSpace(raw)
	if s == "" {
		return ""
	}
	switch strings.ToLower(s) {
	case "critical":
		return "Critical"
	case "important":
		return "Important"
	case "moderate":
		return "Moderate"
	case "low":
		return "Low"
	default:
		return s
	}
}

// orderAndCapPackages stably orders package refs (security first, then highest
// severity) and truncates to max entries so heartbeat frames stay bounded.
func orderAndCapPackages(refs []SecurityPackageRef, max int) []SecurityPackageRef {
	if len(refs) == 0 {
		return nil
	}
	ordered := make([]SecurityPackageRef, len(refs))
	copy(ordered, refs)
	sort.SliceStable(ordered, func(i, j int) bool {
		if ordered[i].IsSecurity != ordered[j].IsSecurity {
			return ordered[i].IsSecurity
		}
		return severityRank(ordered[i].Severity) > severityRank(ordered[j].Severity)
	})
	if len(ordered) > max {
		ordered = ordered[:max]
	}
	return ordered
}

// parseOsRelease is a pure parser for os-release style KEY=VALUE content.
// It returns the distribution ID, VERSION_ID and VERSION_CODENAME (any may be
// empty). Quoted values are unwrapped.
func parseOsRelease(content string) (id, versionID, codename string) {
	scanner := bufio.NewScanner(strings.NewReader(content))
	for scanner.Scan() {
		line := strings.TrimSpace(scanner.Text())
		if line == "" || strings.HasPrefix(line, "#") {
			continue
		}
		key, value, ok := strings.Cut(line, "=")
		if !ok {
			continue
		}
		key = strings.TrimSpace(key)
		value = strings.Trim(strings.TrimSpace(value), `"'`)
		switch key {
		case "ID":
			id = value
		case "VERSION_ID":
			versionID = value
		case "VERSION_CODENAME":
			codename = value
		}
	}
	return id, versionID, codename
}

// readOsReleaseInfo loads /etc/os-release (falling back to /usr/lib/os-release)
// and extracts distro metadata. Failures yield empty strings and never error,
// so heartbeat collection is never jeopardized.
func readOsReleaseInfo() (id, versionID, codename string) {
	for _, path := range []string{"/etc/os-release", "/usr/lib/os-release"} {
		data, err := os.ReadFile(path)
		if err != nil {
			continue
		}
		id, versionID, codename = parseOsRelease(string(data))
		if id != "" || versionID != "" || codename != "" {
			return id, versionID, codename
		}
	}
	return "", "", ""
}
