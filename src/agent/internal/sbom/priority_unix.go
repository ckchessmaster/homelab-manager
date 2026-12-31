//go:build linux

package sbom

import (
	"context"
	"os/exec"
	"strings"
)

// buildSyftCommand creates the syft subprocess at reduced CPU priority on
// Unix-like hosts: syft runs under `nice -n 10`, wrapped in `ionice -c3`
// (idle I/O class) when ionice is on PATH. Missing nice/ionice fall back to
// a plain exec — priority softening must never fail SBOM collection.
//
// The wrapper is only used when the resolved syft path is a real binary; the
// fake-syft test scripts (POSIX sh) work identically under nice.
func buildSyftCommand(ctx context.Context, syftPath string, args []string) *exec.Cmd {
	nicePath, niceErr := exec.LookPath("nice")
	if niceErr != nil {
		return exec.CommandContext(ctx, syftPath, args...)
	}

	wrapped := []string{"-n", "10", syftPath}
	wrapped = append(wrapped, args...)

	if ionicePath, err := exec.LookPath("ionice"); err == nil && strings.TrimSpace(ionicePath) != "" {
		cmd := exec.CommandContext(ctx, ionicePath, append([]string{"-c3", nicePath}, wrapped...)...)
		return cmd
	}

	return exec.CommandContext(ctx, nicePath, wrapped...)
}
