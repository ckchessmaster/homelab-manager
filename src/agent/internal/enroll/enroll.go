package enroll

import (
	"context"
	"fmt"
	"time"
)

// StageTokenAndScheduleRestart writes the new token to the service definition
// and schedules a delayed restart. Returns an error if staging fails.
// The caller is responsible for sending ENROLL_TOKEN_ACK before restart executes.
func StageTokenAndScheduleRestart(
	ctx context.Context,
	token string,
	hubURL string,
	nodeID string,
) error {
	// Platform-specific implementation in enroll_windows.go / enroll_unix.go
	return stageTokenAndScheduleRestart(ctx, token, hubURL, nodeID, "")
}

// StageTokenAndScheduleRestartWithFallback is StageTokenAndScheduleRestart with
// an additional fallback hub URL: the agent's currently-configured --hub-url
// (cfg.HubURL). It is used ONLY by the Windows localized-fallback path, where
// `sc.exe qc` output cannot be parsed and the service command line must be
// rebuilt from the running executable. When the ENROLL_TOKEN envelope carries
// no hub URL (the backend intentionally omits it so agents keep their existing
// working hub), the fallback keeps the rebuilt command line pointing at the hub
// the agent already uses instead of dropping --hub-url entirely.
func StageTokenAndScheduleRestartWithFallback(
	ctx context.Context,
	token string,
	hubURL string,
	nodeID string,
	fallbackHubURL string,
) error {
	return stageTokenAndScheduleRestart(ctx, token, hubURL, nodeID, fallbackHubURL)
}

// ScheduleDelayedRestart schedules a detached delayed restart after the specified delay.
// This runs in a detached process so the agent can survive its own restart.
func ScheduleDelayedRestart(delay time.Duration) error {
	return scheduleDelayedRestart(delay)
}

// ExtractTokenPrefix returns the first 11 characters of a token for safe logging.
func ExtractTokenPrefix(token string) string {
	if len(token) <= 11 {
		return token
	}
	return token[:11]
}

func validateToken(token string) error {
	if token == "" {
		return fmt.Errorf("token is empty")
	}
	if len(token) < 11 || token[:5] != "cpat_" {
		return fmt.Errorf("invalid token format (expected cpat_... prefix)")
	}
	return nil
}