package enroll

import (
	"strings"
	"testing"
)

func TestTokenizeCommandLine(t *testing.T) {
	cases := []struct {
		name     string
		line     string
		expected []string
	}{
		{
			name:     "quoted exe with spaces",
			line:     `"C:\Program Files\ControlPlaneAgent\controlplane-agent.exe" --hub-url "wss://cp.example.com/agent-hub" --token "cpat_abc" --node-id "guid-1"`,
			expected: []string{`C:\Program Files\ControlPlaneAgent\controlplane-agent.exe`, "--hub-url", "wss://cp.example.com/agent-hub", "--token", "cpat_abc", "--node-id", "guid-1"},
		},
		{
			name:     "unquoted simple",
			line:     `/usr/bin/controlplane-agent --token cpat_abc`,
			expected: []string{"/usr/bin/controlplane-agent", "--token", "cpat_abc"},
		},
		{
			name:     "escaped quote inside quotes",
			line:     `"cmd /c ""echo hi""" --token x`,
			expected: []string{`cmd /c "echo hi"`, "--token", "x"},
		},
		{
			name:     "multiple spaces collapse",
			line:     `a.exe   --token    x`,
			expected: []string{"a.exe", "--token", "x"},
		},
	}

	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			got := tokenizeCommandLine(tc.line)
			if len(got) != len(tc.expected) {
				t.Fatalf("tokenize(%q) = %v, want %v", tc.line, got, tc.expected)
			}
			for i := range got {
				if got[i] != tc.expected[i] {
					t.Fatalf("tokenize(%q)[%d] = %q, want %q", tc.line, i, got[i], tc.expected[i])
				}
			}
		})
	}
}

func TestMergeServiceArgs_ReplacesTokenAndPreservesFlags(t *testing.T) {
	existing := `"C:\Program Files\ControlPlaneAgent\controlplane-agent.exe" --hub-url "wss://cp.example.com/agent-hub" --token "cpat_oldtok" --insecure --node-id "11111111-2222-3333-4444-555555555555"`

	merged, err := MergeServiceArgs(existing, "cpat_newtok", "wss://new.example.com/agent-hub", "aaaa-bbbb")
	if err != nil {
		t.Fatalf("MergeServiceArgs: %v", err)
	}

	// New token in, old token out.
	if !strings.Contains(merged, "--token cpat_newtok") && !strings.Contains(merged, `--token "cpat_newtok"`) {
		t.Fatalf("merged command line missing new token: %s", merged)
	}
	if strings.Contains(merged, "cpat_oldtok") {
		t.Fatalf("merged command line still contains old token: %s", merged)
	}
	// Unknown flag preserved (review #2: --insecure must survive).
	if !strings.Contains(merged, "--insecure") {
		t.Fatalf("merged command line dropped --insecure: %s", merged)
	}
	// hub-url and node-id updated in place.
	if !strings.Contains(merged, "wss://new.example.com/agent-hub") {
		t.Fatalf("merged command line missing updated hub-url: %s", merged)
	}
	if !strings.Contains(merged, "aaaa-bbbb") || strings.Contains(merged, "11111111-2222") {
		t.Fatalf("merged command line did not update node-id: %s", merged)
	}
	// Exe path with spaces stays quoted exactly once (no double wrapping).
	if !strings.HasPrefix(merged, `"C:\Program Files\ControlPlaneAgent\controlplane-agent.exe"`) {
		t.Fatalf("exe path not quoted correctly: %s", merged)
	}
	if strings.HasPrefix(merged, `""`) {
		t.Fatalf("command line double-wrapped in quotes: %s", merged)
	}
}

func TestMergeServiceArgs_EmptyHubNodeKeepsExisting(t *testing.T) {
	existing := `agent.exe --hub-url "wss://old/agent-hub" --token oldtok --node-id guid-old`

	merged, err := MergeServiceArgs(existing, "cpat_new", "", "")
	if err != nil {
		t.Fatalf("MergeServiceArgs: %v", err)
	}
	if !strings.Contains(merged, "wss://old/agent-hub") {
		t.Fatalf("empty hubURL must keep existing hub-url: %s", merged)
	}
	if !strings.Contains(merged, "guid-old") {
		t.Fatalf("empty nodeID must keep existing node-id: %s", merged)
	}
	if !strings.Contains(merged, "cpat_new") {
		t.Fatalf("new token missing: %s", merged)
	}
}

func TestMergeServiceArgs_AppendsMissingToken(t *testing.T) {
	existing := `agent.exe --insecure`

	merged, err := MergeServiceArgs(existing, "cpat_appended", "", "")
	if err != nil {
		t.Fatalf("MergeServiceArgs: %v", err)
	}
	if !strings.Contains(merged, "--token cpat_appended") {
		t.Fatalf("missing --token appended: %s", merged)
	}
	if !strings.Contains(merged, "--insecure") {
		t.Fatalf("--insecure dropped: %s", merged)
	}
}

func TestMergeServiceArgs_EqualsForm(t *testing.T) {
	existing := `agent.exe --token=cpat_old --node-id=guid-1`

	merged, err := MergeServiceArgs(existing, "cpat_new", "", "guid-2")
	if err != nil {
		t.Fatalf("MergeServiceArgs: %v", err)
	}
	if strings.Contains(merged, "cpat_old") {
		t.Fatalf("equals-form token not replaced: %s", merged)
	}
	if !strings.Contains(merged, "cpat_new") || !strings.Contains(merged, "guid-2") {
		t.Fatalf("equals-form merge wrong: %s", merged)
	}
}

func TestMergeServiceArgs_EmptyInput(t *testing.T) {
	if _, err := MergeServiceArgs("", "cpat_x", "", ""); err == nil {
		t.Fatal("expected error for empty command line")
	}
	if _, err := MergeServiceArgs("   ", "cpat_x", "", ""); err == nil {
		t.Fatal("expected error for whitespace command line")
	}
}

func TestBuildServiceCommandLine_QuotesOnlyWhenNeeded(t *testing.T) {
	got := buildServiceCommandLine(`C:\Program Files\a.exe`, []string{"--token", "cpat_x", "--insecure"})
	want := `"C:\Program Files\a.exe" --token cpat_x --insecure`
	if got != want {
		t.Fatalf("buildServiceCommandLine = %q, want %q", got, want)
	}
}

func TestBuildScConfigArgs_TwoSeparateArgvEntries(t *testing.T) {
	// sc.exe requires "binPath=" and the value as TWO SEPARATE argv entries
	// (review #1): a single concatenated token hides the option name inside
	// one quoted string, so sc.exe never sees a binPath= assignment and the
	// service update silently fails.
	newCmd := `"C:\Program Files\ControlPlaneAgent\controlplane-agent.exe" --token cpat_unitest`
	args := BuildScConfigArgs("ControlPlaneAgent", newCmd)

	if len(args) != 4 {
		t.Fatalf("BuildScConfigArgs = %v, want 4 entries", args)
	}
	if args[0] != "config" || args[1] != "ControlPlaneAgent" {
		t.Fatalf("unexpected config argv prefix: %v", args)
	}
	if args[2] != "binPath=" {
		t.Fatalf("argv[2] = %q, want bare %q (option name must not carry the value)", args[2], "binPath=")
	}
	if args[3] != newCmd {
		t.Fatalf("argv[3] = %q, want the unmodified command line %q", args[3], newCmd)
	}
	// Guard against regressing to the concatenated single-token form.
	for _, a := range args {
		if strings.Contains(a, "binPath= ") {
			t.Fatalf("argv entry concatenates the binPath option with its value: %q", a)
		}
	}
}

func TestBuildFallbackBinPath_QuotesExeWithSpaces(t *testing.T) {
	// review #2: an unquoted C:\Program Files\... exe path was concatenated
	// into the fallback command line and then split by tokenizeCommandLine
	// into "C:\Program" + "Files\..." fragments, corrupting binPath.
	exe := `C:\Program Files\ControlPlaneAgent\controlplane-agent.exe`
	line := BuildFallbackBinPath(exe, "wss://cp.example.com/agent-hub", "guid-123")

	if !strings.HasPrefix(line, `"`+exe+`"`) {
		t.Fatalf("fallback binPath does not quote the exe path: %s", line)
	}

	// Round-trip: the fallback line must survive MergeServiceArgs with the
	// exe path intact, existing flags preserved, and the new token in place.
	merged, err := MergeServiceArgs(line, "cpat_new", "", "")
	if err != nil {
		t.Fatalf("MergeServiceArgs(fallback): %v", err)
	}
	tokens := tokenizeCommandLine(merged)
	if len(tokens) == 0 || tokens[0] != exe {
		t.Fatalf("exe path corrupted through round-trip: got %v, want first token %q", tokens, exe)
	}
	if !strings.Contains(merged, "cpat_new") ||
		!strings.Contains(merged, "wss://cp.example.com/agent-hub") ||
		!strings.Contains(merged, "guid-123") {
		t.Fatalf("fallback merge lost flags: %s", merged)
	}
}

func TestBuildFallbackBinPath_NoOptionalFlags(t *testing.T) {
	line := BuildFallbackBinPath(`C:\agent.exe`, "", "")
	if line != `C:\agent.exe` {
		t.Fatalf("BuildFallbackBinPath = %q, want bare exe path", line)
	}
}

func TestParseBinaryPathName(t *testing.T) {
	qc := `
[SC] QueryServiceConfig SUCCESS

SERVICE_NAME: ControlPlaneAgent
        TYPE               : 10  WIN32_OWN_PROCESS
        START_TYPE         : 2   AUTO_START
        BINARY_PATH_NAME   : "C:\Program Files\ControlPlaneAgent\controlplane-agent.exe" --hub-url "wss://x/agent-hub" --token "cpat_old"
        STARTUP_TYPE       : 2
`
	got := ParseBinaryPathName(qc)
	if !strings.Contains(got, "controlplane-agent.exe") || !strings.Contains(got, "--token") {
		t.Fatalf("ParseBinaryPathName = %q", got)
	}
	if ParseBinaryPathName("garbage output") != "" {
		t.Fatal("expected empty for unparseable output")
	}
}

// The backend omits hubUrl on ENROLL_TOKEN envelopes (remote enrollment) so
// agents never overwrite their working wss:// hub with the admin browser's
// (potentially scheme-downgraded) request URL. Both flag forms must survive an
// empty-hubURL merge untouched.
func TestMergeServiceArgs_PreservesWssHubURL_WhenEnvelopeHubURLEmpty(t *testing.T) {
	existing := `"C:\Program Files\ControlPlaneAgent\controlplane-agent.exe" --hub-url "wss://cp.example.com/agent-hub" --token cpat_old --insecure`

	merged, err := MergeServiceArgs(existing, "cpat_new", "", "")
	if err != nil {
		t.Fatalf("MergeServiceArgs: %v", err)
	}
	if !strings.Contains(merged, "wss://cp.example.com/agent-hub") {
		t.Fatalf("empty hubURL downgraded/dropped the existing wss hub-url: %s", merged)
	}
	if strings.Contains(merged, "ws://") {
		t.Fatalf("merge introduced a plaintext ws:// URL: %s", merged)
	}

	// Equals form must be preserved as-is too.
	existingEq := `agent.exe --hub-url=wss://cp.example.com/agent-hub --token=cpat_old`
	mergedEq, err := MergeServiceArgs(existingEq, "cpat_new", "", "")
	if err != nil {
		t.Fatalf("MergeServiceArgs(equals form): %v", err)
	}
	if !strings.Contains(mergedEq, "--hub-url=wss://cp.example.com/agent-hub") {
		t.Fatalf("equals-form wss hub-url not preserved: %s", mergedEq)
	}
}

// Simulates the Windows localized-fallback path (`sc.exe qc` unparseable):
// the envelope carries no hub URL, so the agent's configured --hub-url must be
// used to rebuild the service command line instead of dropping the hub target.
func TestBuildFallbackBinPath_UsesFallbackHubURL_WhenQcUnparseable(t *testing.T) {
	const envelopeHubURL = "" // backend omits hubUrl on remote enrollment
	const configuredHubURL = "wss://cp.example.com/agent-hub"

	resolved := ResolveHubURLForFallback(envelopeHubURL, configuredHubURL)
	if resolved != configuredHubURL {
		t.Fatalf("ResolveHubURLForFallback = %q, want %q", resolved, configuredHubURL)
	}

	line := BuildFallbackBinPath(`C:\agent.exe`, resolved, "guid-123")
	if !strings.Contains(line, configuredHubURL) {
		t.Fatalf("fallback binPath lost the configured hub-url: %s", line)
	}

	// Round-trip: the rebuilt line must survive MergeServiceArgs with the token
	// swapped and the hub-url still intact.
	merged, err := MergeServiceArgs(line, "cpat_new", "", "")
	if err != nil {
		t.Fatalf("MergeServiceArgs(fallback): %v", err)
	}
	if !strings.Contains(merged, configuredHubURL) || !strings.Contains(merged, "cpat_new") {
		t.Fatalf("fallback merge lost hub-url or token: %s", merged)
	}

	// Envelope-provided URL still wins when present.
	if got := ResolveHubURLForFallback("wss://envelope/agent-hub", configuredHubURL); got != "wss://envelope/agent-hub" {
		t.Fatalf("ResolveHubURLForFallback ignored the envelope hub URL: %q", got)
	}
	// Both empty => no hub flag at all (existing behavior preserved).
	if got := ResolveHubURLForFallback("", ""); got != "" {
		t.Fatalf("ResolveHubURLForFallback = %q, want empty", got)
	}
}