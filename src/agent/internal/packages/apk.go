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
	// available, one 'name-installed < name-candidate' line per package.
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
//	openssl-3.1.4-r5 < openssl-3.1.4-r6
//	musl-1.2.4_r2 < musl-1.2.5_r0
//
// i.e. '<name>-<installed-version> < <name>-<candidate-version>' — both sides
// are full apk package atoms separated by ' < '. Lines without the '<'
// separator are ignored.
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
// name/installed/candidate parts. Real Alpine output separates the two full
// package atoms with ' < ':
//
//	openssl-3.1.4-r5 < openssl-3.1.4-r6
//
// The line is split at the FIRST '<' (versions never contain one) and both
// whitespace-padded sides trimmed, so the canonical ' < ' separator and minor
// spacing variants all parse. Each 'name-version' atom is split with
// splitApkNameVersion (the last dash whose remainder starts with a digit —
// names may contain dashes), so the returned installed/candidate strings are
// VERSIONS WITHOUT the package name (the wire contract for
// SecurityPackageRef.InstalledVersion/CandidateVersion). Lines whose atoms do
// not carry a parseable version are rejected.
func parseApkVersionLine(line string) (name, installed, candidate string, ok bool) {
	separator := strings.IndexByte(line, '<')
	if separator < 0 {
		return "", "", "", false
	}
	installedToken := strings.TrimSpace(line[:separator])
	candidateToken := strings.TrimSpace(line[separator+1:])
	if installedToken == "" || candidateToken == "" {
		return "", "", "", false
	}

	name, installedVer := splitApkNameVersion(installedToken)
	if name == "" || installedVer == "" {
		return "", "", "", false
	}
	candidateName, candidateVer := splitApkNameVersion(candidateToken)
	if candidateName == "" || candidateVer == "" {
		return "", "", "", false
	}
	return name, installedVer, candidateVer, true
}
