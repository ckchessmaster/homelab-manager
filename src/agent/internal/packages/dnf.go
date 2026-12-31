package packages

import (
	"bufio"
	"bytes"
	"context"
	"os/exec"
	"regexp"
	"strings"
	"time"
)

var (
	// Advisory identifiers across RHEL-family and Fedora tooling, e.g.
	// RHSA-2024:1234, RHBA-2024:1234, FEDORA-2024-abc123def, ELBA-2024:1234,
	// DSA-5700-1.
	advisoryIDPattern = regexp.MustCompile(`\b(?:RHSA|RHBA|RHNA|FEDORA|ELBA|ELS|DSA)-[0-9][0-9A-Za-z:._-]*\b`)
	cvePattern        = regexp.MustCompile(`CVE-\d{4}-\d+`)
	severityWordPatt  = regexp.MustCompile(`(?i)\b(critical|important|moderate|low)\b`)
)

// maxAdvisoryInfoLookups bounds how many advisories we expand with
// `dnf updateinfo info` to extract CVE ids (contract: cap at 10).
const maxAdvisoryInfoLookups = 10

type DnfInspector struct{}

func NewDnfInspector() *DnfInspector {
	return &DnfInspector{}
}

func (d *DnfInspector) Name() string {
	return "dnf"
}

func (d *DnfInspector) Inspect(ctx context.Context) (*PackageSummary, error) {
	// updateinfo can be slow; keep a hard deadline but allow more headroom.
	ctx, cancel := context.WithTimeout(ctx, 60*time.Second)
	defer cancel()

	summary := &PackageSummary{
		PackageManager: "dnf",
	}
	applyOsReleaseInfo(summary)

	// dnf check-update exits with 100 if updates are available, 0 if no updates, 1 on error
	var checkOut []byte
	cmd := exec.CommandContext(ctx, "dnf", "check-update", "-q")
	out, err := cmd.Output()
	checkOut = out
	if err != nil {
		if exitErr, ok := err.(*exec.ExitError); ok && exitErr.ExitCode() == 100 {
			// Expected returncode when updates are available
		} else {
			return summary, nil
		}
	}

	upgradable, versions := parseDnfCheckUpdate(string(checkOut))
	summary.UpgradableCount = upgradable

	// Security advisory details (best-effort; never fail the heartbeat).
	var advisories []SecurityPackageRef
	if listOut, lerr := runDnfCommand(ctx, "dnf", "updateinfo", "list", "--security", "--available"); lerr == nil {
		advisories = parseDnfUpdateinfoList(string(listOut), versions)
	} else if altOut, altErr := runDnfCommand(ctx, "dnf", "updateinfo", "list", "security"); altErr == nil {
		advisories = parseDnfUpdateinfoList(string(altOut), versions)
	}

	if len(advisories) > 0 {
		// Expand a bounded number of advisories to pull CVE ids out of
		// `dnf updateinfo info` output.
		limit := len(advisories)
		if limit > maxAdvisoryInfoLookups {
			limit = maxAdvisoryInfoLookups
		}
		for i := 0; i < limit; i++ {
			if advisories[i].AdvisoryId == "" {
				continue
			}
			infoOut, infoErr := runDnfCommand(ctx, "dnf", "updateinfo", "info", advisories[i].AdvisoryId)
			if infoErr != nil {
				continue
			}
			if cves := extractCveIds(string(infoOut)); len(cves) > 0 {
				advisories[i].CveIds = cves
			}
		}
		summary.SecurityPackages = orderAndCapPackages(advisories, maxSecurityPackages)
		summary.SecurityCount = len(advisories)
		return summary, nil
	}

	// Fallback: minimal installs without updateinfo metadata keep the existing
	// `dnf updateinfo -q --security summary` counting behavior.
	secCmd := exec.CommandContext(ctx, "dnf", "updateinfo", "-q", "--security", "summary")
	if secOut, err := secCmd.Output(); err == nil {
		secScanner := bufio.NewScanner(bytes.NewReader(secOut))
		for secScanner.Scan() {
			l := strings.ToLower(secScanner.Text())
			if strings.Contains(l, "security notice") || strings.Contains(l, "security update") {
				summary.SecurityCount++
			}
		}
	}

	return summary, nil
}

// runDnfCommand executes a dnf subcommand and returns its output, treating
// dnf's informational exit codes as success when output was produced.
func runDnfCommand(ctx context.Context, name string, args ...string) ([]byte, error) {
	cmd := exec.CommandContext(ctx, name, args...)
	out, err := cmd.Output()
	if err != nil {
		if exitErr, ok := err.(*exec.ExitError); ok && len(out) > 0 && exitErr.ExitCode() == 100 {
			return out, nil
		}
		return nil, err
	}
	return out, nil
}

// parseDnfCheckUpdate is a pure parser for `dnf check-update -q` output. It
// returns the upgradable package count (identical semantics to the previous
// inline scanner) plus a name->version map built from the same lines so
// advisory entries can be enriched with package versions.
func parseDnfCheckUpdate(output string) (upgradable int, versions map[string]string) {
	versions = make(map[string]string)
	scanner := bufio.NewScanner(strings.NewReader(output))
	for scanner.Scan() {
		line := strings.TrimSpace(scanner.Text())
		if line == "" || strings.HasPrefix(line, "Security:") {
			continue
		}
		fields := strings.Fields(line)
		if len(fields) >= 2 {
			upgradable++
			versions[fields[0]] = fields[1]
		}
	}
	return upgradable, versions
}

// parseDnfUpdateinfoList is a pure parser for `dnf updateinfo list --security
// --available` style output. It supports both the RHEL shape
// (`RHSA-2024:1234  Critical/Sec.  dnf-0:4.3.0-1.fc38 x86_64 rhel`) and the
// Fedora/Oracle shape (`FEDORA-2024-abc123 Critical dnf ...`,
// `ELBA-2024:1234 dnf-0:4.3.0-1.fc38 x86_64 fc38 dnf-updates`).
func parseDnfUpdateinfoList(output string, versions map[string]string) []SecurityPackageRef {
	var refs []SecurityPackageRef
	seen := make(map[string]bool)

	scanner := bufio.NewScanner(strings.NewReader(output))
	for scanner.Scan() {
		line := strings.TrimSpace(scanner.Text())
		if line == "" {
			continue
		}
		advisoryID := advisoryIDPattern.FindString(line)
		if advisoryID == "" {
			continue
		}
		if seen[advisoryID] {
			continue
		}
		seen[advisoryID] = true

		ref := SecurityPackageRef{
			IsSecurity: true,
			AdvisoryId: advisoryID,
		}
		if m := severityWordPatt.FindStringSubmatch(line); len(m) > 1 {
			ref.Severity = normalizeSeverity(m[1])
		}

		// Map the advisory to its package via NEVRA-ish tokens.
		for _, f := range strings.Fields(line) {
			if advisoryIDPattern.MatchString(f) {
				continue
			}
			name, ok := advisoryPackageName(f)
			if !ok {
				continue
			}
			ref.Name = name
			if v, found := versions[name]; found {
				ref.InstalledVersion = v
				ref.CandidateVersion = v
			}
			break
		}

		refs = append(refs, ref)
	}
	return refs
}

var archTokens = map[string]bool{
	"x86_64": true, "noarch": true, "i686": true, "i386": true,
	"aarch64": true, "armv7hl": true, "ppc64le": true, "s390x": true,
}

// advisoryPackageName extracts the package name from an RPM token such as
// `dnf-0:4.3.0-1.fc38` or `kernel-core-6.5.0-1.fc38`. The name ends at the
// first hyphen that is followed by a digit (versions/epochs start with
// digits). Arch tokens and tokens without a version part are rejected.
func advisoryPackageName(token string) (string, bool) {
	if token == "" || archTokens[strings.ToLower(token)] {
		return "", false
	}
	for i := 0; i+1 < len(token); i++ {
		if token[i] == '-' && token[i+1] >= '0' && token[i+1] <= '9' {
			name := token[:i]
			if name != "" {
				return name, true
			}
			return "", false
		}
	}
	return "", false
}

// extractCveIds pulls all CVE identifiers out of arbitrary text.
func extractCveIds(text string) []string {
	matches := cvePattern.FindAllString(text, -1)
	seen := make(map[string]bool, len(matches))
	var cves []string
	for _, m := range matches {
		if !seen[m] {
			seen[m] = true
			cves = append(cves, m)
		}
	}
	return cves
}
