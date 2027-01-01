//go:build !windows

package enroll

import (
	"strings"
	"testing"
)

func TestUpdateExecStart_ReplacesTokenInPlace(t *testing.T) {
	line := `ExecStart=/usr/bin/controlplane-agent --hub-url wss://cp.example.com/agent-hub --token cpat_oldtoken123 --insecure`

	got, replaced, err := updateExecStart(line, "cpat_newtoken456", "", "")
	if err != nil || !replaced {
		t.Fatalf("updateExecStart err=%v replaced=%v", err, replaced)
	}
	if strings.Contains(got, "cpat_oldtoken123") {
		t.Fatalf("old token still present: %s", got)
	}
	if !strings.Contains(got, "--token cpat_newtoken456") {
		t.Fatalf("new token missing: %s", got)
	}
	if !strings.Contains(got, "--insecure") {
		t.Fatalf("--insecure dropped: %s", got)
	}
	if !strings.Contains(got, "wss://cp.example.com/agent-hub") {
		t.Fatalf("hub-url dropped: %s", got)
	}
}

func TestUpdateExecStart_AppendsMissingToken(t *testing.T) {
	line := `ExecStart=/usr/bin/controlplane-agent --hub-url wss://x/agent-hub`

	got, replaced, err := updateExecStart(line, "cpat_appended", "", "")
	if err != nil || !replaced {
		t.Fatalf("updateExecStart err=%v replaced=%v", err, replaced)
	}
	if !strings.HasSuffix(got, "--token cpat_appended") {
		t.Fatalf("token not appended: %s", got)
	}
}

func TestUpdateExecStart_UpdatesHubAndNodeWhenProvided(t *testing.T) {
	line := `ExecStart=agent --hub-url wss://old/agent-hub --token cpat_x --node-id guid-old`

	got, _, err := updateExecStart(line, "cpat_x", "wss://new/agent-hub", "guid-new")
	if err != nil {
		t.Fatalf("updateExecStart: %v", err)
	}
	if !strings.Contains(got, "wss://new/agent-hub") || strings.Contains(got, "wss://old") {
		t.Fatalf("hub-url not updated: %s", got)
	}
	if !strings.Contains(got, "guid-new") || strings.Contains(got, "guid-old") {
		t.Fatalf("node-id not updated: %s", got)
	}
}

func TestValidateToken(t *testing.T) {
	if err := validateToken("cpat_abcdefghij"); err != nil {
		t.Fatalf("valid token rejected: %v", err)
	}
	if err := validateToken(""); err == nil {
		t.Fatal("empty token accepted")
	}
	if err := validateToken("short"); err == nil {
		t.Fatal("short token accepted")
	}
	if err := validateToken("hostguid-1234"); err == nil {
		t.Fatal("non-cpat token accepted")
	}
}

func TestExtractTokenPrefix(t *testing.T) {
	if got := ExtractTokenPrefix("cpat_abcdefghijklmn"); got != "cpat_abcdef" {
		t.Fatalf("ExtractTokenPrefix = %q", got)
	}
	if got := ExtractTokenPrefix("short"); got != "short" {
		t.Fatalf("ExtractTokenPrefix short = %q", got)
	}
}