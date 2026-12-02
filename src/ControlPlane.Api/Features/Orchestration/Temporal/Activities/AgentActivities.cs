using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Features.Orchestration.Temporal.Activities.Models;
using ControlPlane.Api.Storage;
using Microsoft.EntityFrameworkCore;
using Temporalio.Activities;

namespace ControlPlane.Api.Features.Orchestration.Temporal.Activities;

public class AgentActivities : IAgentActivities
{
    private readonly AgentConnectionManager _connectionManager;
    private readonly IAgentCommandExecutor _commandExecutor;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IWorkflowLogEmitter _logEmitter;
    private readonly ILogger<AgentActivities> _logger;

    public AgentActivities(
        AgentConnectionManager connectionManager,
        IAgentCommandExecutor commandExecutor,
        IServiceScopeFactory scopeFactory,
        IWorkflowLogEmitter logEmitter,
        ILogger<AgentActivities> logger)
    {
        _connectionManager = connectionManager;
        _commandExecutor = commandExecutor;
        _scopeFactory = scopeFactory;
        _logEmitter = logEmitter;
        _logger = logger;
    }

    private static CancellationToken GetActivityCancellationToken() =>
        ActivityExecutionContext.HasCurrent
            ? ActivityExecutionContext.Current.CancellationToken
            : CancellationToken.None;

    private static (string Command, string[] Args) BuildUpgradeCommand(string? rawOsFamily)
    {
        var osFamily = rawOsFamily?.ToLowerInvariant() ?? "";

        if (osFamily.Contains("rhel") || osFamily.Contains("centos") || osFamily.Contains("fedora"))
        {
            return (
                "sh",
                new[]
                {
                    "-c",
                    "dnf upgrade -y --refresh || { STATUS=$?; echo \"[UPGRADE] dnf upgrade returned status $STATUS. Checking system consistency...\"; if dnf check >/dev/null 2>&1; then echo \"[UPGRADE] dnf check passed: package database consistent.\"; exit 0; fi; exit $STATUS; }"
                });
        }

        if (osFamily.Contains("windows"))
        {
            return (
                "powershell.exe",
                new[]
                {
                    "-NoProfile",
                    "-NonInteractive",
                    "-ExecutionPolicy",
                    "Bypass",
                    "-Command",
                    "$ErrorActionPreference = 'Stop'; " +
                    "try { " +
                    "  Write-Output '[UPGRADE] Initializing Windows Update session...'; " +
                    "  $session = New-Object -ComObject Microsoft.Update.Session; " +
                    "  $searcher = $session.CreateUpdateSearcher(); " +
                    "  $results = $searcher.Search(\"IsInstalled=0 and Type='Software' and IsHidden=0\"); " +
                    "  if ($results.Updates.Count -eq 0) { Write-Output '[UPGRADE] No pending Windows updates found.'; exit 0 }; " +
                    "  Write-Output ('[UPGRADE] Found ' + $results.Updates.Count + ' pending update(s). Downloading...'); " +
                    "  $downloader = $session.CreateUpdateDownloader(); " +
                    "  $downloader.Updates = $results.Updates; " +
                    "  $downloader.Download(); " +
                    "  Write-Output '[UPGRADE] Download complete. Installing updates...'; " +
                    "  $installer = $session.CreateUpdateInstaller(); " +
                    "  $installer.Updates = $results.Updates; " +
                    "  $installResult = $installer.Install(); " +
                    "  Write-Output ('[UPGRADE] Installation finished with resultCode: ' + $installResult.ResultCode); " +
                    "  if ($installResult.RebootRequired) { Write-Output '[UPGRADE] Reboot is required by one or more updates.' }; " +
                    "  exit 0 " +
                    "} catch { " +
                    "  Write-Error $_.Exception.Message; " +
                    "  exit 1 " +
                    "}"
                });
        }

        // Resilient Debian / Ubuntu noninteractive dist-upgrade with automated remediation and lock timeout
        return (
            "sh",
            new[]
            {
                "-c",
                "export DEBIAN_FRONTEND=noninteractive\n" +
                "export NEEDRESTART_MODE=a\n" +
                "unset NEEDRESTART_SUSPEND\n" +
                "export APT_LISTCHANGES_FRONTEND=none\n" +
                "export UCF_FORCE_CONFOLD=1\n" +
                "apt-get update -o Acquire::Retries=3 -o DPkg::Lock::Timeout=60 || true\n" +
                "apt-get dist-upgrade -y \\\n" +
                "  -o Dpkg::Options::=\"--force-confdef\" \\\n" +
                "  -o Dpkg::Options::=\"--force-confold\" \\\n" +
                "  -o Dpkg::Options::=\"--force-confmiss\" \\\n" +
                "  -o DPkg::Lock::Timeout=60 \\\n" +
                "  -o Acquire::Retries=3 \\\n" +
                "  --fix-missing\n" +
                "STATUS=$?\n" +
                "if [ $STATUS -ne 0 ]; then\n" +
                "  echo \"[UPGRADE] apt-get dist-upgrade returned exit code $STATUS. Attempting auto-remediation (dpkg --configure -a, apt-get install -f)...\"\n" +
                "  dpkg --configure -a --force-confdef --force-confold || true\n" +
                "  apt-get install -f -y -o Dpkg::Options::=\"--force-confdef\" -o Dpkg::Options::=\"--force-confold\" -o DPkg::Lock::Timeout=60 || true\n" +
                "  echo \"[UPGRADE] Resuming package upgrade following auto-remediation...\"\n" +
                "  apt-get dist-upgrade -y \\\n" +
                "    -o Dpkg::Options::=\"--force-confdef\" \\\n" +
                "    -o Dpkg::Options::=\"--force-confold\" \\\n" +
                "    -o Dpkg::Options::=\"--force-confmiss\" \\\n" +
                "    -o DPkg::Lock::Timeout=60 \\\n" +
                "    -o Acquire::Retries=3 \\\n" +
                "    --fix-missing\n" +
                "  STATUS=$?\n" +
                "fi\n" +
                "exit $STATUS"
            });
    }

    [Activity]
    public async Task<AgentStartUpgradeResult> StartPackageUpgradeAsync(AgentUpgradeInput input)
    {
        var ct = GetActivityCancellationToken();

        if (!_connectionManager.IsOnline(input.HostId))
        {
            throw new InvalidOperationException("Target host agent is transiently offline.");
        }

        var isSimulated = _connectionManager.GetSession(input.HostId)?.IsSimulated == true;
        var supportsDetached = isSimulated || _connectionManager.HasCapability(input.HostId, "detached_commands");
        if (!supportsDetached)
        {
            await _logEmitter.EmitLogAsync(
                input.JobId,
                "system",
                "[UPGRADE] Agent does not advertise detached_commands capability; falling back to legacy streaming execution.",
                ct);
            return new AgentStartUpgradeResult(true, DetachedSupported: false, AlreadyStarted: false, State: "legacy", ExitCode: null, Message: "Legacy fallback");
        }

        var (command, args) = BuildUpgradeCommand(input.OsFamily);

        AgentDetachedCommandResponse resp;
        try
        {
            resp = await _commandExecutor.StartDetachedCommandAsync(
                input.HostId,
                input.JobId,
                command,
                args,
                cancellationToken: ct);
        }
        catch (TimeoutException ex)
        {
            throw new InvalidOperationException(
                $"Timed out starting detached package upgrade on host '{input.Hostname}': {ex.Message}",
                ex);
        }

        if (!resp.Accepted)
        {
            var err = resp.Error ?? "Detached command was not accepted by agent.";
            throw new InvalidOperationException(
                $"Transient failure starting detached package upgrade on host '{input.Hostname}': {err}");
        }

        var effectiveState = string.IsNullOrWhiteSpace(resp.State) ? "running" : resp.State.Trim().ToLowerInvariant();
        await _logEmitter.EmitLogAsync(
            input.JobId,
            "system",
            $"[UPGRADE] Started detached package upgrade on host '{input.Hostname}' (alreadyStarted={resp.AlreadyStarted}, state={effectiveState}).",
            ct);

        return new AgentStartUpgradeResult(
            Success: true,
            DetachedSupported: true,
            AlreadyStarted: resp.AlreadyStarted,
            State: effectiveState,
            ExitCode: resp.ExitCode,
            Message: resp.Error ?? "Detached package upgrade started.");
    }

    [Activity]
    public async Task<AgentPollUpgradeResult> PollPackageUpgradeStatusAsync(AgentPollUpgradeInput input)
    {
        var ct = GetActivityCancellationToken();

        if (!_connectionManager.IsOnline(input.HostId))
        {
            return new AgentPollUpgradeResult(
                State: "offline",
                ExitCode: null,
                NextLogOffset: input.LogOffset,
                AgentOffline: true,
                Message: "Agent temporarily offline; waiting for reconnection.");
        }

        AgentDetachedCommandResponse resp;
        try
        {
            resp = await _commandExecutor.PollDetachedCommandAsync(
                input.HostId,
                input.JobId,
                input.LogOffset,
                input.MaxBytes,
                cancellationToken: ct);
        }
        catch (TimeoutException ex)
        {
            return new AgentPollUpgradeResult(
                State: "offline",
                ExitCode: null,
                NextLogOffset: input.LogOffset,
                AgentOffline: true,
                Message: ex.Message);
        }

        if (resp.Lines is { Count: > 0 })
        {
            foreach (var line in resp.Lines)
            {
                await _logEmitter.EmitLogAsync(input.JobId, "stdout", line, ct);
            }
        }

        var nextOffset = Math.Max(input.LogOffset, resp.NextLogOffset);
        var state = resp.State?.Trim().ToLowerInvariant() ?? string.Empty;

        if ((!resp.Accepted && (string.IsNullOrEmpty(state) || state == "offline")) || state == "offline")
        {
            return new AgentPollUpgradeResult(
                State: "offline",
                ExitCode: null,
                NextLogOffset: nextOffset,
                AgentOffline: true,
                Message: resp.Error ?? "Agent temporarily offline; waiting for reconnection.");
        }

        switch (state)
        {
            case "completed":
                await _logEmitter.EmitLogAsync(
                    input.JobId,
                    "system",
                    "[UPGRADE] Detached package upgrade completed successfully (exit code 0).",
                    ct);
                return new AgentPollUpgradeResult(
                    State: "completed",
                    ExitCode: resp.ExitCode ?? 0,
                    NextLogOffset: nextOffset,
                    AgentOffline: false,
                    Message: "Detached package upgrade completed successfully.");

            case "failed":
                var failDetail = resp.Error ?? "unknown error";
                await _logEmitter.EmitLogAsync(
                    input.JobId,
                    "system",
                    $"[UPGRADE] Error: Detached package upgrade failed (exit code {resp.ExitCode}): {failDetail}",
                    ct);
                return new AgentPollUpgradeResult(
                    State: "failed",
                    ExitCode: resp.ExitCode,
                    NextLogOffset: nextOffset,
                    AgentOffline: false,
                    Message: $"Detached package upgrade failed (exit code {resp.ExitCode}): {failDetail}");

            case "not_found":
                var notFoundMsg = resp.Error ?? "Detached package upgrade state not found on agent.";
                await _logEmitter.EmitLogAsync(
                    input.JobId,
                    "system",
                    $"[UPGRADE] Error: {notFoundMsg}",
                    ct);
                return new AgentPollUpgradeResult(
                    State: "not_found",
                    ExitCode: resp.ExitCode,
                    NextLogOffset: nextOffset,
                    AgentOffline: false,
                    Message: notFoundMsg);

            case "running":
                return new AgentPollUpgradeResult(
                    State: "running",
                    ExitCode: null,
                    NextLogOffset: nextOffset,
                    AgentOffline: false,
                    Message: null);

            default:
                return new AgentPollUpgradeResult(
                    State: "offline",
                    ExitCode: null,
                    NextLogOffset: nextOffset,
                    AgentOffline: true,
                    Message: resp.Error ?? "Agent temporarily offline; waiting for reconnection.");
        }
    }

    [Activity]
    public async Task<AgentUpgradeResult> UpgradePackagesAsync(AgentUpgradeInput input)
    {
        var (command, args) = BuildUpgradeCommand(input.OsFamily);

        await _logEmitter.EmitLogAsync(
            input.JobId,
            "system",
            $"[UPGRADE] Executing package upgrade via {command} {string.Join(' ', args)}"
        );

        using var heartbeatCts = new CancellationTokenSource();
        var heartbeatTask = Task.Run(async () =>
        {
            while (!heartbeatCts.Token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(15), heartbeatCts.Token);
                    ActivityExecutionContext.Current.Heartbeat("Package upgrade execution in progress");
                }
                catch
                {
                    break;
                }
            }
        });

        try
        {
            var result = await _commandExecutor.ExecuteCommandAsync(
                input.HostId,
                input.JobId,
                command,
                args
            );

            if (!result.Success)
            {
                var errorMsg = $"Package upgrade failed with exit code {result.ExitCode}: {result.ErrorMessage ?? "unknown error"}";
                await _logEmitter.EmitLogAsync(input.JobId, "system", $"[UPGRADE] Error: {errorMsg}");
                return new AgentUpgradeResult(false, result.ExitCode, errorMsg);
            }

            var successMsg = "Package upgrade completed successfully.";
            await _logEmitter.EmitLogAsync(input.JobId, "system", $"[UPGRADE] {successMsg}");
            return new AgentUpgradeResult(true, 0, successMsg);
        }
        finally
        {
            heartbeatCts.Cancel();
            try { await heartbeatTask; } catch { }
        }
    }

    [Activity]
    public async Task<AgentRebootResult> InitiateRebootAsync(AgentRebootInput input)
    {
        var ct = GetActivityCancellationToken();
        var attempt = ActivityExecutionContext.HasCurrent ? ActivityExecutionContext.Current.Info.Attempt : 1;

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var host = await db.Hosts.FirstOrDefaultAsync(h => h.Id == input.HostId, ct);

        var pendingReboot = host?.Agent?.PendingReboot ?? false;
        var needsReboot = input.AlwaysReboot || pendingReboot;

        if (!needsReboot && _connectionManager.IsOnline(input.HostId))
        {
            var isWindows = input.OsFamily?.ToLowerInvariant().Contains("windows") == true;
            string command;
            string[] args;

            if (isWindows)
            {
                command = "powershell.exe";
                var winScript =
                    "$k1 = 'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\WindowsUpdate\\Auto Update\\RebootRequired'; " +
                    "$k2 = 'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Component Based Servicing\\RebootPending'; " +
                    "$k3 = 'HKLM:\\SYSTEM\\CurrentControlSet\\Control\\Session Manager'; " +
                    "if ((Test-Path $k1) -or (Test-Path $k2) -or ((Get-ItemProperty $k3 -Name PendingFileRenameOperations -ErrorAction SilentlyContinue).PendingFileRenameOperations)) { exit 0 } else { exit 1 }";
                args = new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", winScript };
            }
            else
            {
                command = "sh";
                var checkScript = "if [ -f /var/run/reboot-required ] || [ -f /run/reboot-required ]; then exit 0; fi; if command -v needrestart >/dev/null 2>&1 && needrestart -b 2>/dev/null | grep -Eq 'NEEDRESTART-KSTA: [23]'; then exit 0; fi; if command -v needs-restarting >/dev/null 2>&1 && ! needs-restarting -r >/dev/null 2>&1; then exit 0; fi; exit 1";
                args = new[] { "-c", checkScript };
            }

            var probeResult = await _commandExecutor.ExecuteCommandAsync(
                input.HostId,
                input.JobId,
                command,
                args,
                ct
            );
            if (probeResult.Success)
            {
                needsReboot = true;
                if (host != null)
                {
                    host.Agent.PendingReboot = true;
                    await db.SaveChangesAsync(ct);
                }
                await _logEmitter.EmitLogAsync(input.JobId, "system", "[REBOOT] Live probe detected pending reboot flag on node. Proceeding with reboot.", ct);
            }
        }

        if (!needsReboot)
        {
            await _logEmitter.EmitLogAsync(input.JobId, "system", "[REBOOT] No pending reboot required for host; skipping host reboot.", ct);
            return new AgentRebootResult(true, true, null, "Skipped: Host does not require a reboot.");
        }

        if (!_connectionManager.IsOnline(input.HostId))
        {
            if (attempt > 1)
            {
                var retrySnap = _connectionManager.GetRebootSnapshot(input.HostId);
                await _logEmitter.EmitLogAsync(
                    input.JobId,
                    "system",
                    $"[REBOOT] Retry attempt {attempt}: host is already offline; assuming previous CMD_REBOOT took effect.",
                    ct);
                return new AgentRebootResult(
                    Success: true,
                    Skipped: false,
                    PreRebootKernel: retrySnap.KernelVersion,
                    Message: "Host is already offline on retry; assuming previous CMD_REBOOT took effect.",
                    PreRebootBootId: retrySnap.BootId,
                    PreRebootSessionId: retrySnap.SessionId,
                    RebootDispatchedAt: DateTimeOffset.UtcNow);
            }

            var offlineMsg = $"Cannot initiate reboot: Agent for host '{input.Hostname}' is currently offline.";
            await _logEmitter.EmitLogAsync(input.JobId, "system", $"[REBOOT] Error: {offlineMsg}", ct);
            throw new InvalidOperationException(offlineMsg);
        }

        // Capture pre-reboot identity snapshot for deterministic post-reboot verification
        var snapshot = _connectionManager.GetRebootSnapshot(input.HostId);
        var preRebootKernel = snapshot.KernelVersion ?? _connectionManager.GetKernelVersion(input.HostId);
        var preRebootBootId = snapshot.BootId;
        var preRebootSessionId = snapshot.SessionId;
        var rebootDispatchedAt = DateTimeOffset.UtcNow;

        if (!string.IsNullOrWhiteSpace(preRebootKernel) || !string.IsNullOrWhiteSpace(preRebootBootId))
        {
            var identityParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(preRebootKernel))
            {
                identityParts.Add($"kernel={preRebootKernel}");
            }
            if (!string.IsNullOrWhiteSpace(preRebootBootId))
            {
                identityParts.Add($"bootId={preRebootBootId}");
            }
            await _logEmitter.EmitLogAsync(
                input.JobId,
                "system",
                $"[REBOOT] Pre-reboot identity recorded: {string.Join(", ", identityParts)}",
                ct);
        }

        var rebootEnvelope = new AgentCommandEnvelope
        {
            Type = "CMD_REBOOT",
            JobId = input.JobId,
            Command = "systemctl",
            Args = new[] { "reboot" }
        };

        await _logEmitter.EmitLogAsync(
            input.JobId,
            "system",
            $"[REBOOT] Dispatching CMD_REBOOT handshake to agent on host '{input.Hostname}'...",
            ct
        );

        var dispatched = await _connectionManager.SendCommandAsync(input.HostId, rebootEnvelope, ct);
        if (!dispatched)
        {
            var dispatchError = "Failed to dispatch CMD_REBOOT envelope to agent over WebSocket.";
            await _logEmitter.EmitLogAsync(input.JobId, "system", $"[REBOOT] Error: {dispatchError}", ct);
            throw new InvalidOperationException(dispatchError);
        }

        // Wait for REBOOT_COMMENCING acknowledgment
        var timeout = TimeSpan.FromSeconds(input.HandshakeTimeoutSeconds);
        var acknowledged = await _connectionManager.WaitForRebootCommencingAsync(input.HostId, timeout, ct);
        if (acknowledged)
        {
            await _logEmitter.EmitLogAsync(input.JobId, "system", "[REBOOT] Agent acknowledged REBOOT_COMMENCING. System restart initiated.", ct);
        }
        else
        {
            await _logEmitter.EmitLogAsync(input.JobId, "system", "[REBOOT] Warning: No immediate REBOOT_COMMENCING acknowledgment received. Proceeding with disconnect watch.", ct);
        }

        return new AgentRebootResult(
            Success: true,
            Skipped: false,
            PreRebootKernel: preRebootKernel,
            Message: "Reboot handshake completed. Awaiting node restart.",
            PreRebootBootId: preRebootBootId,
            PreRebootSessionId: preRebootSessionId,
            RebootDispatchedAt: rebootDispatchedAt);
    }

    [Activity]
    public async Task<AgentCheckReconnectedResult> CheckAgentReconnectedAsync(AgentCheckReconnectedInput input)
    {
        var ct = GetActivityCancellationToken();
        var snap = _connectionManager.GetRebootSnapshot(input.HostId);
        var disconnectObserved = input.DisconnectObserved
            || !snap.IsOnline
            || (snap.LastDisconnectedAt.HasValue
                && input.RebootDispatchedAt.HasValue
                && snap.LastDisconnectedAt.Value >= input.RebootDispatchedAt.Value);

        if (_connectionManager.GetSession(input.HostId)?.IsSimulated == true)
        {
            await _logEmitter.EmitLogAsync(
                input.JobId,
                "system",
                $"[REBOOT] Node '{input.Hostname}' back online (simulated session).",
                ct);
            return new AgentCheckReconnectedResult(
                Reconnected: true,
                DisconnectObserved: true,
                AgentOnline: true,
                KernelVersion: snap.KernelVersion,
                CurrentBootId: snap.BootId,
                Message: "Simulated agent reconnected.");
        }

        bool reconnected = false;
        string statusMessage;

        if (!string.IsNullOrWhiteSpace(input.PreRebootBootId))
        {
            if (snap.IsOnline
                && !string.IsNullOrWhiteSpace(snap.BootId)
                && !string.Equals(snap.BootId, input.PreRebootBootId, StringComparison.OrdinalIgnoreCase))
            {
                reconnected = true;
                statusMessage = $"Agent reconnected with new BootId ({input.PreRebootBootId} -> {snap.BootId}).";
            }
            else if (snap.IsOnline)
            {
                statusMessage = "Agent is still online with pre-reboot BootId; awaiting reboot completion.";
            }
            else
            {
                statusMessage = "Agent is offline; waiting for reboot to complete.";
            }
        }
        else
        {
            if (snap.IsOnline && disconnectObserved)
            {
                var sessionFresh = string.IsNullOrWhiteSpace(input.PreRebootSessionId)
                    || string.IsNullOrWhiteSpace(snap.SessionId)
                    || !string.Equals(snap.SessionId, input.PreRebootSessionId, StringComparison.OrdinalIgnoreCase);

                var localDisconnectReconnect = snap.LastDisconnectedAt.HasValue
                    && snap.ConnectedAt.HasValue
                    && snap.ConnectedAt.Value > snap.LastDisconnectedAt.Value
                    && sessionFresh;

                var minElapsedSatisfied = !input.RebootDispatchedAt.HasValue
                    || DateTimeOffset.UtcNow >= input.RebootDispatchedAt.Value.AddSeconds(10);

                var remoteObservedReconnect = !snap.LastDisconnectedAt.HasValue
                    && minElapsedSatisfied
                    && snap.ConnectedAt.HasValue
                    && input.RebootDispatchedAt.HasValue
                    && snap.ConnectedAt.Value > input.RebootDispatchedAt.Value.AddSeconds(5)
                    && (string.IsNullOrWhiteSpace(input.PreRebootSessionId)
                        || !string.Equals(snap.SessionId, input.PreRebootSessionId, StringComparison.OrdinalIgnoreCase));

                if (localDisconnectReconnect || remoteObservedReconnect)
                {
                    reconnected = true;
                    statusMessage = "Agent reconnected with fresh session after observed disconnect.";
                }
                else
                {
                    statusMessage = "Agent online but fresh post-reboot session not yet confirmed.";
                }
            }
            else if (snap.IsOnline)
            {
                statusMessage = "Agent has not disconnected yet; awaiting reboot.";
            }
            else
            {
                statusMessage = "Agent is offline; waiting for reboot to complete.";
            }
        }

        if (reconnected)
        {
            var postKernel = snap.KernelVersion ?? _connectionManager.GetKernelVersion(input.HostId);
            var bootChangeDetail = !string.IsNullOrWhiteSpace(input.PreRebootBootId) && !string.IsNullOrWhiteSpace(snap.BootId)
                ? $" BootId changed: {input.PreRebootBootId} -> {snap.BootId}."
                : string.Empty;

            if (!string.IsNullOrWhiteSpace(postKernel))
            {
                if (!string.IsNullOrWhiteSpace(input.PreRebootKernel)
                    && !string.Equals(input.PreRebootKernel, postKernel, StringComparison.OrdinalIgnoreCase))
                {
                    await _logEmitter.EmitLogAsync(
                        input.JobId,
                        "system",
                        $"[REBOOT] Node back online. Kernel updated to: {postKernel} (previous: {input.PreRebootKernel}).{bootChangeDetail}",
                        ct);
                }
                else
                {
                    await _logEmitter.EmitLogAsync(
                        input.JobId,
                        "system",
                        $"[REBOOT] Node back online. Running kernel: {postKernel}.{bootChangeDetail}",
                        ct);
                }
            }
            else
            {
                await _logEmitter.EmitLogAsync(
                    input.JobId,
                    "system",
                    $"[REBOOT] Node back online. WebSocket connection re-established.{bootChangeDetail}",
                    ct);
            }

            return new AgentCheckReconnectedResult(
                Reconnected: true,
                DisconnectObserved: true,
                AgentOnline: true,
                KernelVersion: postKernel,
                CurrentBootId: snap.BootId,
                Message: statusMessage);
        }

        return new AgentCheckReconnectedResult(
            Reconnected: false,
            DisconnectObserved: disconnectObserved,
            AgentOnline: snap.IsOnline,
            KernelVersion: snap.KernelVersion,
            CurrentBootId: snap.BootId,
            Message: statusMessage);
    }

    [Activity]
    public async Task<AgentReconnectResult> AwaitReconnectionAsync(AgentReconnectInput input)
    {
        if (input.RebootSkipped)
        {
            await _logEmitter.EmitLogAsync(input.JobId, "system", "[REBOOT] Host reboot was skipped; skipping await reconnection step.");
            return new AgentReconnectResult(true, null, "Skipped: Host was not rebooted.");
        }

        var timeout = TimeSpan.FromSeconds(input.TimeoutSeconds);
        await _logEmitter.EmitLogAsync(
            input.JobId,
            "system",
            $"[REBOOT] Waiting up to {timeout.TotalSeconds}s for host '{input.Hostname}' to restart and re-establish agent connection..."
        );

        using var heartbeatCts = new CancellationTokenSource();
        var heartbeatTask = Task.Run(async () =>
        {
            while (!heartbeatCts.Token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), heartbeatCts.Token);
                    ActivityExecutionContext.Current.Heartbeat("Waiting for agent WebSocket reconnection");
                }
                catch
                {
                    break;
                }
            }
        });

        try
        {
            var session = await _connectionManager.WaitForReconnectAsync(input.HostId, timeout);

            // Allow initial heartbeat to populate running kernel details
            string? postRebootKernel = null;
            for (var i = 0; i < 20; i++)
            {
                postRebootKernel = _connectionManager.GetKernelVersion(input.HostId);
                if (!string.IsNullOrEmpty(postRebootKernel))
                {
                    break;
                }
                await Task.Delay(250);
            }

            if (!string.IsNullOrWhiteSpace(postRebootKernel))
            {
                if (!string.IsNullOrWhiteSpace(input.PreRebootKernel) && !string.Equals(input.PreRebootKernel, postRebootKernel, StringComparison.OrdinalIgnoreCase))
                {
                    await _logEmitter.EmitLogAsync(input.JobId, "system", $"[REBOOT] Node back online. Kernel updated to: {postRebootKernel} (previous: {input.PreRebootKernel})");
                }
                else
                {
                    await _logEmitter.EmitLogAsync(input.JobId, "system", $"[REBOOT] Node back online. Running kernel: {postRebootKernel}");
                }
            }
            else
            {
                await _logEmitter.EmitLogAsync(input.JobId, "system", "[REBOOT] Node back online. WebSocket connection re-established.");
            }

            return new AgentReconnectResult(true, postRebootKernel, "Agent reconnected successfully.");
        }
        catch (TimeoutException)
        {
            var msg = $"Reboot timeout: Host '{input.Hostname}' failed to reconnect within {timeout.TotalSeconds} seconds.";
            await _logEmitter.EmitLogAsync(input.JobId, "system", $"[REBOOT] Error: {msg}");
            return new AgentReconnectResult(false, null, msg);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error awaiting reconnection for host {HostId}", input.HostId);
            var msg = $"Reconnection error: {ex.Message}";
            await _logEmitter.EmitLogAsync(input.JobId, "system", $"[REBOOT] Error: {msg}");
            return new AgentReconnectResult(false, null, msg);
        }
        finally
        {
            heartbeatCts.Cancel();
            try { await heartbeatTask; } catch { }
        }
    }
}
