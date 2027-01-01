//go:build windows

package enroll

import (
	"context"
	"fmt"
	"os"
	"os/exec"
	"syscall"
	"time"

	"golang.org/x/sys/windows"
)

const serviceName = "ControlPlaneAgent"

func stageTokenAndScheduleRestart(ctx context.Context, token, hubURL, nodeID, fallbackHubURL string) error {
	if err := validateToken(token); err != nil {
		return err
	}

	// Best effort: read the CURRENT service binPath so every existing flag
	// (--insecure, custom args, ...) survives the rewrite (review #2). When
	// `sc.exe qc` output cannot be parsed (localized Windows), fall back to
	// the running executable path and rebuild the credential flags only.
	existing := ""
	if out, err := exec.CommandContext(ctx, "sc.exe", "qc", serviceName).Output(); err == nil {
		existing = ParseBinaryPathName(string(out))
	}
	if existing == "" {
		exePath, err := os.Executable()
		if err != nil || exePath == "" {
			return fmt.Errorf("failed to determine executable path and service binPath")
		}
		// Build via buildServiceCommandLine so an exe path containing spaces
		// (C:\Program Files\...) stays quoted through the tokenizer instead of
		// being split into fragments (review #2). When the ENROLL_TOKEN
		// envelope carries no hub URL (the backend omits it so the agent keeps
		// its existing working --hub-url), the agent's configured hub URL is
		// used so the rebuilt command line never loses the hub target.
		existing = BuildFallbackBinPath(exePath, ResolveHubURLForFallback(hubURL, fallbackHubURL), nodeID)
	}

	// Merge the new token in place, preserving all other flags.
	newCmd, err := MergeServiceArgs(existing, token, hubURL, nodeID)
	if err != nil {
		return fmt.Errorf("failed to merge service command line: %w", err)
	}

	// Update service configuration via sc.exe. "binPath=" and the command
	// line value are TWO SEPARATE argv entries (review #1): Go's exec layer
	// then wraps only the value in quotes, producing the canonical
	// `binPath= "\"C:\Program Files\...\agent.exe\" --token x"` command line
	// that sc.exe's option parser recognizes. A single concatenated
	// "binPath= <value>" token hides the option name inside one quoted string
	// and the update silently fails.
	// Note: we never log the full command line or token!
	// (Run() instead of capturing output: sc.exe failure text could echo the
	// command line, which contains the raw token.)
	scCmd := exec.CommandContext(ctx, "sc.exe", BuildScConfigArgs(serviceName, newCmd)...)
	if err := scCmd.Run(); err != nil {
		return fmt.Errorf("sc.exe config failed: %w", err)
	}

	// Schedule detached delayed restart. On failure, best-effort RESTORE the
	// ORIGINAL service command line so the on-disk service definition never
	// diverges from the backend's rolled-back DB state (split-brain, review
	// note): a later manual restart would otherwise pick up a token the
	// backend has already rolled back. context.Background() because the
	// enrollment ctx may itself be canceled and the restore must still run;
	// Run() (not Output()) because sc.exe failure text could echo the command
	// line, which contains a token.
	if err := scheduleDelayedRestart(2 * time.Second); err != nil {
		_ = exec.CommandContext(context.Background(), "sc.exe", BuildScConfigArgs(serviceName, existing)...).Run()
		return err
	}
	return nil
}

func scheduleDelayedRestart(delay time.Duration) error {
	// Build PowerShell command for delayed restart
	psCommand := fmt.Sprintf("Start-Sleep -Seconds %d; Restart-Service %s -Force", int(delay.Seconds()), serviceName)

	cmd := exec.Command("powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", psCommand)
	// CREATE_NO_WINDOW (not DETACHED_PROCESS): Windows PowerShell 5.1 requires
	// a console host to initialize — mirrors runner/detached_windows.go.
	cmd.SysProcAttr = &syscall.SysProcAttr{
		CreationFlags: windows.CREATE_NEW_PROCESS_GROUP | windows.CREATE_NO_WINDOW,
	}

	if err := cmd.Start(); err != nil {
		return fmt.Errorf("failed to schedule restart: %w", err)
	}

	// Reap the child so it does not linger as a zombie handle.
	go func() { _ = cmd.Wait() }()

	// Don't wait - let it run detached
	return nil
}