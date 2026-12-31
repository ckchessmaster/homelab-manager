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

// killProcessTree terminates the syft subprocess. Windows has no POSIX
// process groups here (syft is exec'd directly, never wrapped in a shell),
// so killing the direct process is the complete kill; it is safe to call
// after the process already exited and before Start (no-op).
func killProcessTree(cmd *exec.Cmd) error {
	if cmd == nil || cmd.Process == nil {
		return nil
	}
	return cmd.Process.Kill()
}
