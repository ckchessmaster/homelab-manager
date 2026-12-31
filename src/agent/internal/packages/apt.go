package packages

import (
	"bufio"
	"context"
	"os/exec"
	"regexp"
	"strings"
	"time"
)

var usnPattern = regexp.MustCompile(`USN-\d+-\d+`)

type AptInspector struct{}

func NewAptInspector() *AptInspector {
	return &AptInspector{}
}

func (a *AptInspector) Name() string {
	return "apt"
}

func (a *AptInspector) Inspect(ctx context.Context) (*PackageSummary, error) {
	ctx, cancel := context.WithTimeout(ctx, 15*time.Second)
	defer cancel()

	// apt-get -s upgrade runs a simulation without requiring root or taking locks
	cmd := exec.CommandContext(ctx, "apt-get", "-s", "upgrade")
	out, err := cmd.Output()
	if err != nil {
		// Fallback to apt list --upgradable
		return a.inspectFallback(ctx)
	}

	summary := parseAptUpgradeSimulation(string(out))
	applyOsReleaseInfo(summary)
	return summary, nil
}

func (a *AptInspector) inspectFallback(ctx context.Context) (*PackageSummary, error) {
	cmd := exec.CommandContext(ctx, "apt", "list", "--upgradable")
	out, err := cmd.Output()
	if err != nil {
		return &PackageSummary{PackageManager: "apt"}, nil
	}

	summary := parseAptListUpgradable(string(out))
	applyOsReleaseInfo(summary)
	return summary, nil
}

// applyOsReleaseInfo enriches a summary with /etc/os-release metadata.
func applyOsReleaseInfo(summary *PackageSummary) {
	id, version, codename := readOsReleaseInfo()
	summary.OsDistro = id
	summary.OsVersion = version
	summary.OsCodename = codename
}

// isAptSecurityLine preserves the original heuristic used to classify an
// apt-get simulation line as a security update.
func isAptSecurityLine(line string) bool {
	lower := strings.ToLower(line)
	return strings.Contains(lower, "security") || strings.Contains(lower, "-sec")
}

// parseAptUpgradeSimulation is a pure parser for `apt-get -s upgrade` output.
// Inst lines look like:
//
//	Inst openssl [3.0.13-0ubuntu3.5] (3.0.13-0ubuntu3.6 Ubuntu:24.04/noble-security [amd64])
//
// where the bracket holds the installed version ("new" when the package is not
// installed yet) and the parenthesised group starts with the candidate version.
func parseAptUpgradeSimulation(output string) *PackageSummary {
	summary := &PackageSummary{
		PackageManager: "apt",
	}

	var refs []SecurityPackageRef
	scanner := bufio.NewScanner(strings.NewReader(output))
	for scanner.Scan() {
		line := scanner.Text()
		// Lines starting with 'Inst ' represent an upgradable package
		if !strings.HasPrefix(line, "Inst ") {
			continue
		}
		summary.UpgradableCount++

		fields := strings.Fields(line)
		isSecurity := isAptSecurityLine(line)
		if isSecurity {
			summary.SecurityCount++
		}

		ref := SecurityPackageRef{
			IsSecurity: isSecurity,
		}
		if len(fields) > 1 {
			ref.Name = fields[1]
		}

		// Parse bracketed installed version and parenthesised candidate version.
		for _, f := range fields[2:] {
			switch {
			case strings.HasPrefix(f, "[") && strings.HasSuffix(f, "]"):
				inner := strings.Trim(f, "[]")
				if inner != "" && !strings.EqualFold(inner, "new") {
					ref.InstalledVersion = inner
				}
			case strings.HasPrefix(f, "("):
				inner := strings.TrimPrefix(f, "(")
				if pf := strings.Fields(inner); len(pf) > 0 {
					ref.CandidateVersion = pf[0]
				}
			case ref.InstalledVersion == "" && ref.CandidateVersion == "":
				// Plain "Inst pkg <ver>" form: treat the first bare token as the
				// installed version.
				ref.InstalledVersion = f
			}
		}

		if m := usnPattern.FindString(line); m != "" {
			ref.AdvisoryId = m
		}

		if ref.Name != "" {
			refs = append(refs, ref)
		}
	}

	summary.SecurityPackages = orderAndCapPackages(refs, maxSecurityPackages)
	return summary
}

// parseAptListUpgradable is a pure parser for `apt list --upgradable` output
// (fallback path). Entries look like:
//
//	openssl/noble-updates 3.0.13-0ubuntu3.6 amd64 [upgradable from: 3.0.13-0ubuntu3.5]
func parseAptListUpgradable(output string) *PackageSummary {
	summary := &PackageSummary{
		PackageManager: "apt",
	}

	var refs []SecurityPackageRef
	scanner := bufio.NewScanner(strings.NewReader(output))
	for scanner.Scan() {
		line := scanner.Text()
		if strings.HasPrefix(line, "Listing...") || strings.TrimSpace(line) == "" {
			continue
		}
		summary.UpgradableCount++

		isSecurity := strings.Contains(strings.ToLower(line), "security")
		if isSecurity {
			summary.SecurityCount++
		}

		ref := SecurityPackageRef{IsSecurity: isSecurity}
		fields := strings.Fields(line)
		if len(fields) > 0 {
			name, _, _ := strings.Cut(fields[0], "/")
			ref.Name = name
		}
		if len(fields) > 1 {
			ref.CandidateVersion = fields[1]
		}
		// "[upgradable from: <installed>]"
		for i, f := range fields {
			if f == "[upgradable" && i+2 < len(fields) && fields[i+1] == "from:" {
				ref.InstalledVersion = strings.TrimSuffix(fields[i+2], "]")
				break
			}
		}

		if ref.Name != "" {
			refs = append(refs, ref)
		}
	}

	summary.SecurityPackages = orderAndCapPackages(refs, maxSecurityPackages)
	return summary
}
