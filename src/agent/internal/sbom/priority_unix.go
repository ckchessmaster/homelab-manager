//go:build linux

package sbom

import (
	"context"
	"errors"
	"os/exec"
	"strings"
	"syscall"
)

// buildSyftCommand creates the syft subprocess at reduced CPU priority on
// Unix-like hosts: syft runs under `nice -n 10`, wrapped in `ionice -c3`
// (idle I/O class) when ionice is on PATH. Missing nice/ionice fall back to
// a plain exec — priority softening must never fail SBOM collection.
//
// The wrappers are exec'd DIRECTLY (never through a shell) and syft is placed
// in its OWN process group (Setpgid), so killProcessTree can SIGKILL the
// whole nice/ionice -> syft chain (and any forked grandchildren) on timeout
// or cancellation instead of orphaning it. The wrapper is only used when the
// resolved syft path is a real binary; the fake-syft test scripts (POSIX sh)
// work identically under nice.
func buildSyftCommand(ctx context.Context, syftPath string, args []string) *exec.Cmd {
	nicePath, niceErr := exec.LookPath("nice")
	if niceErr != nil {
		cmd := exec.CommandContext(ctx, syftPath, args...)
		cmd.SysProcAttr = &syscall.SysProcAttr{Setpgid: true}
		return cmd
	}

	wrapped := []string{"-n", "10", syftPath}
	wrapped = append(wrapped, args...)

	var cmd *exec.Cmd
	if ionicePath, err := exec.LookPath("ionice"); err == nil && strings.TrimSpace(ionicePath) != "" {
		cmd = exec.CommandContext(ctx, ionicePath, append([]string{"-c3", nicePath}, wrapped...)...)
	} else {
		cmd = exec.CommandContext(ctx, nicePath, wrapped...)
	}
	// Own process group: the direct child (ionice/nice) leads it and every
	// forked descendant inherits the pgid, so syscall.Kill(-pid, ...) reaches
	// the entire tree.
	cmd.SysProcAttr = &syscall.SysProcAttr{Setpgid: true}
	return cmd
}

// killProcessTree kills the command's ENTIRE process group (SIGKILL) on Unix.
// buildSyftCommand puts syft in its own process group (Setpgid), so the
// negative pid addresses the group — including a nice/ionice wrapper, a
// shell, or any forked grandchild — instead of orphaning everything but the
// direct child. It is safe to call after the process already exited (ESRCH
// is swallowed) and before Start (no-op); callers never need to inspect the
// returned error.
func killProcessTree(cmd *exec.Cmd) error {
	if cmd == nil || cmd.Process == nil {
		return nil
	}
	if err := syscall.Kill(-cmd.Process.Pid, syscall.SIGKILL); err != nil {
		if errors.Is(err, syscall.ESRCH) {
			// Already gone (or the pid was never a group leader): nothing to kill.
			return nil
		}
		// Fall back to the direct child (e.g. the process was reaped and the
		// group no longer exists).
		_ = cmd.Process.Kill()
		return nil
	}
	return nil
}
