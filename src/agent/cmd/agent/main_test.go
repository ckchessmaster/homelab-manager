package main

import (
	"encoding/json"
	"os/exec"
	"path/filepath"
	"runtime"
	"strings"
	"testing"
)

func TestGenerateSessionID(t *testing.T) {
	first := generateSessionID()
	second := generateSessionID()

	if len(first) != 32 {
		t.Fatalf("expected 32-char hex sessionId, got %q (len=%d)", first, len(first))
	}
	if first == second {
		t.Fatalf("expected distinct session IDs across invocations, got %q twice", first)
	}
}

func TestWireProtocolJSONContract(t *testing.T) {
	// Verify HeartbeatPayload JSON field names
	hb := HeartbeatPayload{
		Type:         "HEARTBEAT",
		NodeID:       "node-1",
		BootID:       "boot-abc",
		SessionID:    "sess-123",
		Capabilities: []string{"detached_commands", "boot_id"},
	}
	hbRaw, err := json.Marshal(hb)
	if err != nil {
		t.Fatalf("marshal heartbeat failed: %v", err)
	}
	var hbMap map[string]any
	if err := json.Unmarshal(hbRaw, &hbMap); err != nil {
		t.Fatalf("unmarshal heartbeat map failed: %v", err)
	}
	if hbMap["bootId"] != "boot-abc" || hbMap["sessionId"] != "sess-123" {
		t.Fatalf("unexpected heartbeat wire fields: %s", string(hbRaw))
	}
	caps, ok := hbMap["capabilities"].([]any)
	if !ok || len(caps) != 2 || caps[0] != "detached_commands" || caps[1] != "boot_id" {
		t.Fatalf("unexpected capabilities wire field: %s", string(hbRaw))
	}

	// Verify CommandEnvelope unmarshaling for START_DETACHED_COMMAND / POLL_DETACHED_COMMAND
	inJSON := `{"type":"POLL_DETACHED_COMMAND","jobId":"job-99","requestId":"req-1","logOffset":128,"maxBytes":4096}`
	var env CommandEnvelope
	if err := json.Unmarshal([]byte(inJSON), &env); err != nil {
		t.Fatalf("unmarshal CommandEnvelope failed: %v", err)
	}
	if env.Type != "POLL_DETACHED_COMMAND" || env.JobID != "job-99" || env.RequestID != "req-1" || env.LogOffset != 128 || env.MaxBytes != 4096 {
		t.Fatalf("unexpected CommandEnvelope: %+v", env)
	}

	// Verify DetachedCommandResponse JSON field names
	ec := 0
	resp := DetachedCommandResponse{
		Type:           "DETACHED_COMMAND_RESPONSE",
		NodeID:         "node-1",
		RequestID:      "req-1",
		JobID:          "job-99",
		Accepted:       true,
		AlreadyStarted: false,
		State:          "completed",
		ExitCode:       &ec,
		NextLogOffset:  256,
		Lines:          []string{"ok"},
	}
	respRaw, err := json.Marshal(resp)
	if err != nil {
		t.Fatalf("marshal DetachedCommandResponse failed: %v", err)
	}
	var respMap map[string]any
	if err := json.Unmarshal(respRaw, &respMap); err != nil {
		t.Fatalf("unmarshal response map failed: %v", err)
	}
	for _, key := range []string{"type", "nodeId", "requestId", "jobId", "accepted", "alreadyStarted", "state", "exitCode", "nextLogOffset", "lines"} {
		if _, exists := respMap[key]; !exists {
			t.Errorf("missing expected wire JSON key %q in %s", key, string(respRaw))
		}
	}
}

func TestVersionFlagAndLdflagsInjection(t *testing.T) {
	if Version == "" {
		t.Fatal("expected non-empty default Version")
	}

	binName := "agent-version-test"
	if runtime.GOOS == "windows" {
		binName += ".exe"
	}
	binPath := filepath.Join(t.TempDir(), binName)

	const expected = "9.8.7-test"
	buildCmd := exec.Command("go", "build", "-ldflags=-s -w -X main.Version="+expected, "-o", binPath, ".")
	if out, err := buildCmd.CombinedOutput(); err != nil {
		t.Fatalf("go build failed: %v\n%s", err, string(out))
	}

	verCmd := exec.Command(binPath, "-version")
	out, err := verCmd.CombinedOutput()
	if err != nil {
		t.Fatalf("agent -version failed: %v\n%s", err, string(out))
	}

	got := strings.TrimSpace(string(out))
	if got != expected {
		t.Fatalf("expected -version output %q, got %q", expected, got)
	}
}
