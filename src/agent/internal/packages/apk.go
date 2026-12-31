package packages

import (
	"bufio"
	"context"
	"os/exec"
	"strings"
	"time"
)

// ApkInspector reports pending Alpine package upgrades so Alpine hosts get
// real heartbeat package summaries instead of falling back to noopInspector.
type ApkInspector struct{}

func NewApkInspector() *ApkInspector {
	return &ApkInspector{}
}

func (a *ApkInspector) Name() string {
	return "apk"
}

func (a *ApkInspector) Inspect(ctx context.Context) (*PackageSummary, error) {
	ctx, cancel := context.WithTimeout(ctx, 30*time.Second)
	defer cancel()

	// `apk version -l '<'` lists installed packages with a newer candidate
	// available, one 'name-old<{<candidate' line per package.
	cmd := exec.CommandContext(ctx, "apk", "version", "-l", "<")
	out, err := cmd.Output()
	if err != nil {
		// No upgrades (or apk unavailable): keep a valid empty summary rather
		// than failing the heartbeat.
		return &PackageSummary{PackageManager: "apk"}, nil
	}

	summary := parseApkVersionList(string(out))
	applyOsReleaseInfo(summary)
	return summary, nil
}

// parseApkVersionList is a pure parser for `apk version -l '<'` output. Each
// line looks like:
//
//	openssl-3.1.4-r5<{3.1.4-r6
//	python3-3.12.3-r1<{3.12.4-r0
//
// i.e. '<installed>-<{<candidate'. Lines without the '<{' marker are ignored.
func parseApkVersionList(output string) *PackageSummary {
	summary := &PackageSummary{
		PackageManager: "apk",
	}

	var refs []SecurityPackageRef
	scanner := bufio.NewScanner(strings.NewReader(output))
	for scanner.Scan() {
		line := strings.TrimSpace(scanner.Text())
		if line == "" {
			continue
		}
		name, installed, candidate, ok := parseApkVersionLine(line)
		if !ok {
			continue
		}
		summary.UpgradableCount++
		refs = append(refs, SecurityPackageRef{
			Name:             name,
			InstalledVersion: installed,
			CandidateVersion: candidate,
			IsSecurity:       false,
		})
	}

	summary.SecurityPackages = orderAndCapPackages(refs, maxSecurityPackages)
	return summary
}

// parseApkVersionLine splits one `apk version -l '<'` line into its
// name/installed/candidate parts. The '<{' separator splits installed from
// candidate; the installed package token is '<name>-<version>' where the
// version is the trailing dash-digit segment (shared with the apk inventory
// parser).
func parseApkVersionLine(line string) (name, installed, candidate string, ok bool) {
	parts := strings.SplitN(line, "<{", 2)
	if len(parts) != 2 {
		return "", "", "", false
	}
	installedToken := strings.TrimSuffix(strings.TrimSpace(parts[0]), "<")
	candidate = strings.TrimSpace(parts[1])
	if installedToken == "" || candidate == "" {
		return "", "", "", false
	}
	name, _ = splitApkNameVersion(installedToken)
	if name == "" {
		return "", "", "", false
	}
	return name, installedToken, candidate, true
}
