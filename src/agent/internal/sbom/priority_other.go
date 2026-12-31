//go:build !linux && !windows

package sbom

import (
	"context"
	"os/exec"
)

// buildSyftCommand creates a plain syft subprocess on platforms without a
// dedicated low-priority wrapper (only Linux and Windows are supported for
// chunked SBOM collection).
func buildSyftCommand(ctx context.Context, syftPath string, args []string) *exec.Cmd {
	return exec.CommandContext(ctx, syftPath, args...)
}

// killProcessTree terminates the syft subprocess (no process-group support
// on these platforms; syft is exec'd directly). Safe to call after the
// process already exited and before Start (no-op).
func killProcessTree(cmd *exec.Cmd) error {
	if cmd == nil || cmd.Process == nil {
		return nil
	}
	return cmd.Process.Kill()
}
