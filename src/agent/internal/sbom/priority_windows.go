//go:build windows

package sbom

import (
	"context"
	"os/exec"
	"syscall"
)

// belowNormalPriorityClass is Windows' BELOW_NORMAL_PRIORITY_CLASS (winnt.h
// 0x00004000): syft scans run at reduced scheduling priority so interactive
// users and the OS keep the CPU on chunked SBOM collection.
const belowNormalPriorityClass = 0x00004000

// buildSyftCommand creates the syft subprocess at BELOW_NORMAL priority.
func buildSyftCommand(ctx context.Context, syftPath string, args []string) *exec.Cmd {
	cmd := exec.CommandContext(ctx, syftPath, args...)
	cmd.SysProcAttr = &syscall.SysProcAttr{
		CreationFlags: belowNormalPriorityClass,
	}
	return cmd
}
