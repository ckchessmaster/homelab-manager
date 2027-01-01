package enroll

import (
	"fmt"
	"strings"
)

// Platform-neutral Windows service command-line (binPath) manipulation.
// Kept in an untagged file so the logic is unit-testable on every platform
// even though only Windows consumes it (review #2).

// tokenizeCommandLine splits a Windows service command line into arguments.
// Quoting follows the common service binPath conventions: surrounding quotes
// delimit an argument containing spaces, and a doubled quote ("") inside a
// quoted segment is a literal quote character.
func tokenizeCommandLine(line string) []string {
	var args []string
	var current strings.Builder
	inQuotes := false
	started := false

	flush := func() {
		if started {
			args = append(args, current.String())
			current.Reset()
			started = false
		}
	}

	for i := 0; i < len(line); i++ {
		c := line[i]
		switch {
		case c == '"':
			started = true
			if inQuotes {
				if i+1 < len(line) && line[i+1] == '"' {
					// "" inside a quoted segment: literal quote.
					current.WriteByte('"')
					i++
				} else {
					inQuotes = false
				}
			} else {
				inQuotes = true
			}
		case (c == ' ' || c == '\t') && !inQuotes:
			flush()
		default:
			current.WriteByte(c)
			started = true
		}
	}
	flush()
	return args
}

// quoteArg wraps an argument in double quotes when it contains whitespace.
func quoteArg(s string) string {
	if strings.ContainsAny(s, " \t") {
		return `"` + s + `"`
	}
	return s
}

// buildServiceCommandLine renders an executable path plus arguments as a
// Windows service binPath value (exe quoted only when needed, values quoted
// when they contain whitespace).
func buildServiceCommandLine(exe string, args []string) string {
	parts := make([]string, 0, len(args)+1)
	parts = append(parts, quoteArg(exe))
	for _, a := range args {
		parts = append(parts, quoteArg(a))
	}
	return strings.Join(parts, " ")
}

// MergeServiceArgs rewrites a Windows service binPath command line with a new
// --token value while PRESERVING every other existing flag (e.g. --insecure,
// --server-url, custom tags). When hubURL/nodeID are non-empty the matching
// flags are updated in place; when empty the existing values are kept. When
// --token is absent it is appended.
//
// The returned value is the full command line; callers pass it to
// `sc.exe config <svc> binPath= <value>` via BuildScConfigArgs (review #1).
func MergeServiceArgs(existingCmd, token, hubURL, nodeID string) (string, error) {
	if strings.TrimSpace(existingCmd) == "" {
		return "", fmt.Errorf("existing service command line is empty")
	}

	parts := tokenizeCommandLine(existingCmd)
	if len(parts) == 0 {
		return "", fmt.Errorf("existing service command line is empty")
	}

	exe := parts[0]
	rest := make([]string, 0, len(parts))
	sawToken := false

	for i := 1; i < len(parts); i++ {
		p := parts[i]
		switch {
		case p == "--token":
			if i+1 < len(parts) {
				rest = append(rest, "--token", token)
				i++
				sawToken = true
			} else {
				// Trailing dangling flag: replace with the full pair.
				rest = append(rest, "--token", token)
				sawToken = true
			}
		case strings.HasPrefix(p, "--token="):
			rest = append(rest, "--token", token)
			sawToken = true
		case p == "--hub-url":
			if hubURL != "" && i+1 < len(parts) {
				rest = append(rest, "--hub-url", hubURL)
				i++
			} else if i+1 < len(parts) {
				rest = append(rest, "--hub-url", parts[i+1])
				i++
			} else {
				rest = append(rest, p)
			}
		case strings.HasPrefix(p, "--hub-url="):
			if hubURL != "" {
				rest = append(rest, "--hub-url", hubURL)
			} else {
				rest = append(rest, p)
			}
		case p == "--node-id":
			if i+1 < len(parts) {
				if nodeID != "" {
					rest = append(rest, "--node-id", nodeID)
				} else {
					rest = append(rest, "--node-id", parts[i+1])
				}
				i++
			} else {
				rest = append(rest, p)
			}
		case strings.HasPrefix(p, "--node-id="):
			if nodeID != "" {
				rest = append(rest, "--node-id", nodeID)
			} else {
				rest = append(rest, p)
			}
		default:
			// Preserve unknown flags (--insecure, etc.) untouched.
			rest = append(rest, p)
		}
	}

	if !sawToken {
		rest = append(rest, "--token", token)
	}

	return buildServiceCommandLine(exe, rest), nil
}

// BuildScConfigArgs builds the argv for `sc.exe config <svc> binPath= <value>`.
//
// sc.exe's option parser requires "binPath=" and the command line value to be
// TWO SEPARATE argv entries (review #1). Concatenating them into a single
// token ("binPath= <value>") makes Go's exec layer wrap the whole thing in one
// quoted string, hiding the option name inside quotes so sc.exe never sees a
// binPath= assignment and the service update silently fails. Passed as two
// entries, Go's CreateProcess quoting wraps only the value, producing exactly
// the canonical command line:
//
//	sc.exe config <svc> binPath= "\"C:\Program Files\...\agent.exe\" --token x"
//
// which mirrors the production-proven quoting in NodeAdoptionService's
// PowerShell installer.
func BuildScConfigArgs(serviceName, binPath string) []string {
	return []string{"config", serviceName, "binPath=", binPath}
}

// ResolveHubURLForFallback selects the hub URL used to rebuild a Windows
// service command line when `sc.exe qc` output cannot be parsed (localized
// Windows): the ENROLL_TOKEN envelope-provided URL wins; otherwise the
// agent's configured --hub-url (cfg.HubURL) keeps the rebuilt service pointing
// at the hub it is already using. The backend intentionally omits the envelope
// hub URL on remote enrollment so agents never overwrite a working wss:// URL
// with the admin browser's (potentially scheme-downgraded) request URL.
// Kept platform-neutral (untagged) so the selection is unit-testable on every
// platform even though only the Windows fallback path consumes it.
func ResolveHubURLForFallback(hubURL, fallbackHubURL string) string {
	if hubURL != "" {
		return hubURL
	}
	return fallbackHubURL
}

// BuildFallbackBinPath reconstructs a service command line from the running
// executable for use when `sc.exe qc` output cannot be parsed (review #2).
// The exe path is quoted when it contains whitespace, so paths like
// C:\Program Files\ControlPlaneAgent\controlplane-agent.exe survive a later
// tokenizeCommandLine/MergeServiceArgs round-trip instead of being split into
// "C:\Program" + "Files\ControlPlaneAgent\controlplane-agent.exe" fragments.
func BuildFallbackBinPath(exePath, hubURL, nodeID string) string {
	args := make([]string, 0, 4)
	if hubURL != "" {
		args = append(args, "--hub-url", hubURL)
	}
	if nodeID != "" {
		args = append(args, "--node-id", nodeID)
	}
	return buildServiceCommandLine(exePath, args)
}

// ParseBinaryPathName extracts the binPath value from `sc.exe qc <svc>`
// output. Returns "" when the output cannot be parsed (localized Windows or
// unexpected format) so callers can fall back to os.Executable().
func ParseBinaryPathName(qcOutput string) string {
	for _, raw := range strings.Split(qcOutput, "\n") {
		line := strings.TrimSpace(raw)
		// English Windows: "               BINARY_PATH_NAME : C:\path\agent.exe --token x"
		const marker = "BINARY_PATH_NAME"
		idx := strings.Index(line, marker)
		if idx < 0 {
			continue
		}
		rest := line[idx+len(marker):]
		colon := strings.Index(rest, ":")
		if colon < 0 {
			continue
		}
		value := strings.TrimSpace(rest[colon+1:])
		if value != "" {
			return value
		}
	}
	return ""
}