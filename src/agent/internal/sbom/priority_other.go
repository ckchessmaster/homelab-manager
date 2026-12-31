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
