using System.Collections.Concurrent;
using System.Text;
using ControlPlane.Api.Features.Agents.Messaging;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Features.Jobs;

namespace ControlPlane.Api.Features.Agents;

public class AgentCommandExecutor : IAgentCommandExecutor, IDisposable
{
    private class CommandExecutionState
    {
        public TaskCompletionSource<AgentCommandResult> Tcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public StringBuilder StandardOutput { get; } = new();
        public StringBuilder StandardError { get; } = new();
    }

    private static readonly TimeSpan DefaultDetachedRpcTimeout = TimeSpan.FromSeconds(20);
    private readonly ConcurrentDictionary<Guid, CommandExecutionState> _activeCommands = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<AgentDetachedCommandResponse>> _pendingRpcs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, List<string>> _simulatedDetachedOutputs = new();
    private readonly AgentConnectionManager _connectionManager;
    private readonly ILogger<AgentCommandExecutor> _logger;
    private readonly IServiceProvider? _serviceProvider;
    private readonly IAgentMessageBus? _messageBus;

    public AgentCommandExecutor(
        AgentConnectionManager connectionManager,
        ILogger<AgentCommandExecutor> logger,
        IServiceProvider? serviceProvider = null,
        IAgentMessageBus? messageBus = null)
    {
        _connectionManager = connectionManager;
        _logger = logger;
        _serviceProvider = serviceProvider;
        _messageBus = messageBus;

        if (_messageBus != null)
        {
            _messageBus.OnJobLogReceived += HandleRemoteJobLogAsync;
            _messageBus.OnRpcResponseReceived += HandleRemoteRpcResponseAsync;
        }
    }

    private Task HandleRemoteJobLogAsync(JobLogPayload payload)
    {
        if (_activeCommands.TryGetValue(payload.JobId, out _))
        {
            var frame = new AgentFrameData
            {
                JobId = payload.JobId,
                SequenceId = payload.SequenceId,
                StreamType = payload.StreamType,
                LogLine = payload.LogLine,
                Timestamp = payload.Timestamp
            };
            NotifyFrame(Guid.Empty, frame);
        }
        return Task.CompletedTask;
    }

    private Task HandleRemoteRpcResponseAsync(AgentRpcResponsePayload payload)
    {
        if (!string.IsNullOrWhiteSpace(payload.RequestId) &&
            _pendingRpcs.TryRemove(payload.RequestId, out var tcs))
        {
            tcs.TrySetResult(payload.Response);
        }
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_messageBus != null)
        {
            _messageBus.OnJobLogReceived -= HandleRemoteJobLogAsync;
            _messageBus.OnRpcResponseReceived -= HandleRemoteRpcResponseAsync;
        }
    }

    public async Task<AgentCommandResult> ExecuteCommandAsync(
        Guid hostId,
        Guid jobId,
        string command,
        string[] args,
        CancellationToken cancellationToken = default)
    {
        var session = _connectionManager.GetSession(hostId);
        if (session != null && session.IsSimulated)
        {
            return await ExecuteSimulatedCommandAsync(hostId, jobId, command, args, cancellationToken);
        }

        if (!_connectionManager.IsOnline(hostId))
        {
            return new AgentCommandResult(false, -1, "Target host agent is offline.");
        }

        var state = new CommandExecutionState();
        _activeCommands[jobId] = state;

        using var ctr = cancellationToken.Register(() =>
        {
            if (_activeCommands.TryRemove(jobId, out var removedState))
            {
                removedState.Tcs.TrySetCanceled(cancellationToken);
            }
        });

        var envelope = new AgentCommandEnvelope
        {
            Type = "EXECUTE_COMMAND",
            JobId = jobId,
            Command = command,
            Args = args
        };

        var dispatched = await _connectionManager.SendCommandAsync(hostId, envelope, cancellationToken);
        if (!dispatched)
        {
            _activeCommands.TryRemove(jobId, out _);
            return new AgentCommandResult(false, -1, "Failed to dispatch command envelope to agent.");
        }

        try
        {
            return await state.Tcs.Task;
        }
        catch (OperationCanceledException)
        {
            string stdoutStr, stderrStr;
            lock (state.StandardOutput) { stdoutStr = state.StandardOutput.ToString(); }
            lock (state.StandardError) { stderrStr = state.StandardError.ToString(); }
            return new AgentCommandResult(false, -1, "Command execution was canceled or timed out.", stdoutStr, stderrStr);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error executing command {Command} for job {JobId}", command, jobId);
            string stdoutStr, stderrStr;
            lock (state.StandardOutput) { stdoutStr = state.StandardOutput.ToString(); }
            lock (state.StandardError) { stderrStr = state.StandardError.ToString(); }
            return new AgentCommandResult(false, -1, ex.Message, stdoutStr, stderrStr);
        }
        finally
        {
            _activeCommands.TryRemove(jobId, out _);
        }
    }

    public async Task<AgentDetachedCommandResponse> StartDetachedCommandAsync(
        Guid hostId,
        Guid jobId,
        string command,
        string[] args,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var session = _connectionManager.GetSession(hostId);
        if (session != null && session.IsSimulated)
        {
            var cmdLine = $"{command} {string.Join(" ", args)}".Trim();
            var alreadyStarted = !_simulatedDetachedOutputs.TryAdd(jobId, GetSimulatedLines(cmdLine));
            return new AgentDetachedCommandResponse
            {
                Type = "DETACHED_COMMAND_RESPONSE",
                NodeId = session.NodeId,
                RequestId = requestId,
                JobId = jobId,
                Accepted = true,
                AlreadyStarted = alreadyStarted,
                State = "completed",
                ExitCode = 0,
                NextLogOffset = 0
            };
        }

        if (!_connectionManager.IsOnline(hostId))
        {
            return new AgentDetachedCommandResponse
            {
                RequestId = requestId,
                JobId = jobId,
                Accepted = false,
                Error = "Target host agent is offline."
            };
        }

        var envelope = new AgentCommandEnvelope
        {
            Type = "START_DETACHED_COMMAND",
            JobId = jobId,
            RequestId = requestId,
            Command = command,
            Args = args
        };

        return await SendDetachedRpcAsync(hostId, jobId, requestId, envelope, timeout, cancellationToken);
    }

    public async Task<AgentDetachedCommandResponse> PollDetachedCommandAsync(
        Guid hostId,
        Guid jobId,
        long logOffset,
        int maxBytes = 4096,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var session = _connectionManager.GetSession(hostId);
        if (session != null && session.IsSimulated)
        {
            var lines = _simulatedDetachedOutputs.TryGetValue(jobId, out var stored)
                ? stored
                : new List<string> { "[SUCCESS] Simulated detached execution finished." };

            var totalBytes = lines.Sum(l => (long)Encoding.UTF8.GetByteCount(l) + 1);
            var emittedLines = logOffset == 0 ? new List<string>(lines) : new List<string>();
            return new AgentDetachedCommandResponse
            {
                Type = "DETACHED_COMMAND_RESPONSE",
                NodeId = session.NodeId,
                RequestId = requestId,
                JobId = jobId,
                Accepted = true,
                State = "completed",
                ExitCode = 0,
                NextLogOffset = Math.Max(logOffset, totalBytes),
                Lines = emittedLines
            };
        }

        if (!_connectionManager.IsOnline(hostId))
        {
            return new AgentDetachedCommandResponse
            {
                RequestId = requestId,
                JobId = jobId,
                Accepted = false,
                Error = "Target host agent is offline."
            };
        }

        var effectiveMaxBytes = maxBytes > 0 ? maxBytes : 4096;
        var envelope = new AgentCommandEnvelope
        {
            Type = "POLL_DETACHED_COMMAND",
            JobId = jobId,
            RequestId = requestId,
            LogOffset = logOffset,
            MaxBytes = effectiveMaxBytes
        };

        return await SendDetachedRpcAsync(hostId, jobId, requestId, envelope, timeout, cancellationToken);
    }

    public async Task<AgentDetachedCommandResponse> StartDetachedScriptAsync(
        Guid hostId,
        Guid jobId,
        Guid runHostId,
        string scriptContent,
        string scriptSha256,
        string osType,
        string shell,
        int timeoutSeconds,
        CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var session = _connectionManager.GetSession(hostId);
        if (session != null && session.IsSimulated)
        {
            // Simulated hosts (dev/demo) converge immediately with deterministic
            // output so remediation flows stay end-to-end exercisable.
            _simulatedDetachedOutputs.TryAdd(jobId, new List<string>
            {
                $"[INFO] Simulated remediation script execution finished ({osType}/{shell}, sha256={scriptSha256[..8]}…).",
                "[SUCCESS] Remediation script exited with code 0.",
            });
            return new AgentDetachedCommandResponse
            {
                Type = "DETACHED_COMMAND_RESPONSE",
                NodeId = session.NodeId,
                RequestId = requestId,
                JobId = jobId,
                Accepted = true,
                State = "completed",
                ExitCode = 0,
                NextStdoutOffset = 0,
            };
        }

        if (!_connectionManager.IsOnline(hostId))
        {
            return new AgentDetachedCommandResponse
            {
                RequestId = requestId,
                JobId = jobId,
                Accepted = false,
                Error = "Target host agent is offline.",
            };
        }

        var envelope = new AgentCommandEnvelope
        {
            Type = "START_DETACHED_COMMAND",
            JobId = jobId,
            RequestId = requestId,
            ScriptContent = scriptContent,
            ScriptSha256 = scriptSha256,
            OsType = osType,
            Shell = shell,
            TimeoutSeconds = timeoutSeconds,
            SeparateStreams = true,
            CleanupScriptOnExit = true,
            RunHostId = runHostId.ToString("D"),
            HostId = hostId.ToString("D"),
        };

        return await SendDetachedRpcAsync(hostId, jobId, requestId, envelope, timeout: null, cancellationToken);
    }

    public async Task<AgentDetachedCommandResponse> PollDetachedScriptAsync(
        Guid hostId,
        Guid jobId,
        long stdoutOffset,
        long stderrOffset,
        int maxBytes = 4096,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var requestId = Guid.NewGuid().ToString("N");
        var session = _connectionManager.GetSession(hostId);
        if (session != null && session.IsSimulated)
        {
            var lines = _simulatedDetachedOutputs.TryGetValue(jobId, out var stored)
                ? stored
                : new List<string> { "[SUCCESS] Simulated detached execution finished." };

            return new AgentDetachedCommandResponse
            {
                Type = "DETACHED_COMMAND_RESPONSE",
                NodeId = session.NodeId,
                RequestId = requestId,
                JobId = jobId,
                Accepted = true,
                State = "completed",
                ExitCode = 0,
                StdoutLines = stdoutOffset == 0 ? new List<string>(lines) : new List<string>(),
                NextStdoutOffset = Math.Max(stdoutOffset, lines.Sum(l => (long)Encoding.UTF8.GetByteCount(l) + 1)),
            };
        }

        if (!_connectionManager.IsOnline(hostId))
        {
            return new AgentDetachedCommandResponse
            {
                RequestId = requestId,
                JobId = jobId,
                Accepted = false,
                Error = "Target host agent is offline.",
            };
        }

        var effectiveMaxBytes = maxBytes > 0 ? maxBytes : 4096;
        var envelope = new AgentCommandEnvelope
        {
            Type = "POLL_DETACHED_COMMAND",
            JobId = jobId,
            RequestId = requestId,
            StdoutOffset = Math.Max(0, stdoutOffset),
            StderrOffset = Math.Max(0, stderrOffset),
            MaxBytes = effectiveMaxBytes,
        };

        return await SendDetachedRpcAsync(hostId, jobId, requestId, envelope, timeout, cancellationToken);
    }

    public async Task<bool> CancelCommandAsync(
        Guid hostId,
        Guid jobId,
        string command,
        CancellationToken cancellationToken = default)
    {
        // Routed through AgentConnectionManager, which forwards to the pod
        // holding the WebSocket via the agent message bus (multi-replica safe).
        var sent = await _connectionManager.SendCommandAsync(hostId, new AgentCommandEnvelope
        {
            Type = "CANCEL_COMMAND",
            JobId = jobId,
            Command = command,
        }, cancellationToken);

        if (!sent)
        {
            _logger.LogWarning(
                "CANCEL_COMMAND for job {JobId} (command '{Command}') was not delivered to host {HostId} (agent offline on all pods).",
                jobId, command, hostId);
        }

        return sent;
    }

    public void NotifyDetachedResponse(Guid hostId, AgentDetachedCommandResponse response)
    {
        if (string.IsNullOrWhiteSpace(response.RequestId))
        {
            return;
        }

        if (_pendingRpcs.TryRemove(response.RequestId, out var tcs))
        {
            tcs.TrySetResult(response);
            return;
        }

        if (_messageBus != null)
        {
            _ = _messageBus.PublishRpcResponseAsync(hostId, response);
        }
    }

    private async Task<AgentDetachedCommandResponse> SendDetachedRpcAsync(
        Guid hostId,
        Guid jobId,
        string requestId,
        AgentCommandEnvelope envelope,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<AgentDetachedCommandResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRpcs[requestId] = tcs;

        try
        {
            var dispatched = await _connectionManager.SendCommandAsync(hostId, envelope, cancellationToken);
            if (!dispatched)
            {
                return new AgentDetachedCommandResponse
                {
                    RequestId = requestId,
                    JobId = jobId,
                    Accepted = false,
                    Error = "Failed to dispatch detached command envelope to agent."
                };
            }

            var effectiveTimeout = timeout ?? DefaultDetachedRpcTimeout;
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts.CancelAfter(effectiveTimeout);

            using var registration = linkedCts.Token.Register(() =>
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(cancellationToken);
                }
                else
                {
                    tcs.TrySetException(new TimeoutException(
                        $"Detached command RPC '{envelope.Type}' (request {requestId}) for host {hostId} job {jobId} timed out after {effectiveTimeout.TotalSeconds:F1}s."));
                }
            });

            return await tcs.Task;
        }
        finally
        {
            _pendingRpcs.TryRemove(requestId, out _);
        }
    }

    public void NotifyFrame(Guid hostId, AgentFrameData frame)
    {
        if (!_activeCommands.TryGetValue(frame.JobId, out var state))
        {
            return;
        }

        if (frame.StreamType == "stdout")
        {
            lock (state.StandardOutput)
            {
                state.StandardOutput.AppendLine(frame.LogLine);
            }
        }
        else if (frame.StreamType == "stderr")
        {
            lock (state.StandardError)
            {
                state.StandardError.AppendLine(frame.LogLine);
            }
        }
        else if (frame.StreamType == "system")
        {
            string stdoutStr, stderrStr;
            lock (state.StandardOutput) { stdoutStr = state.StandardOutput.ToString(); }
            lock (state.StandardError) { stderrStr = state.StandardError.ToString(); }

            if (frame.LogLine.Contains("completed successfully", StringComparison.OrdinalIgnoreCase))
            {
                state.Tcs.TrySetResult(new AgentCommandResult(true, 0, null, stdoutStr, stderrStr));
                _activeCommands.TryRemove(frame.JobId, out _);
            }
            else if (frame.LogLine.Contains("exited with code", StringComparison.OrdinalIgnoreCase))
            {
                var exitCode = 1;
                var idx = frame.LogLine.IndexOf("code ", StringComparison.OrdinalIgnoreCase);
                if (idx >= 0 && int.TryParse(frame.LogLine[(idx + 5)..].Trim(), out var parsed))
                {
                    exitCode = parsed;
                }

                state.Tcs.TrySetResult(new AgentCommandResult(false, exitCode, frame.LogLine, stdoutStr, stderrStr));
                _activeCommands.TryRemove(frame.JobId, out _);
            }
            else if (frame.LogLine.Contains("Process error", StringComparison.OrdinalIgnoreCase) ||
                     frame.LogLine.Contains("Failed to start process", StringComparison.OrdinalIgnoreCase) ||
                     frame.LogLine.Contains("Failed to acquire", StringComparison.OrdinalIgnoreCase))
            {
                state.Tcs.TrySetResult(new AgentCommandResult(false, -1, frame.LogLine, stdoutStr, stderrStr));
                _activeCommands.TryRemove(frame.JobId, out _);
            }
        }
    }

    private async Task<AgentCommandResult> ExecuteSimulatedCommandAsync(
        Guid hostId,
        Guid jobId,
        string command,
        string[] args,
        CancellationToken ct)
    {
        var consumer = _serviceProvider != null
            ? (IStepLogConsumer?)_serviceProvider.GetService(typeof(IStepLogConsumer))
            : null;

        var cmdLine = $"{command} {string.Join(" ", args)}".Trim();
        var simulatedLines = GetSimulatedLines(cmdLine);

        long seq = 1;
        foreach (var line in simulatedLines)
        {
            if (ct.IsCancellationRequested) break;

            var frame = new AgentFrameData
            {
                JobId = jobId,
                SequenceId = seq++,
                StreamType = "stdout",
                LogLine = line,
                Timestamp = DateTimeOffset.UtcNow
            };

            if (consumer != null)
            {
                await consumer.ConsumeFrameAsync(hostId, frame, ct);
            }
            await Task.Delay(100, ct);
        }

        var completedFrame = new AgentFrameData
        {
            JobId = jobId,
            SequenceId = seq++,
            StreamType = "system",
            LogLine = "Command completed successfully with code 0",
            Timestamp = DateTimeOffset.UtcNow
        };

        if (consumer != null)
        {
            await consumer.ConsumeFrameAsync(hostId, completedFrame, ct);
        }

        return new AgentCommandResult(true, 0, null, string.Join(Environment.NewLine, simulatedLines), "");
    }

    private static List<string> GetSimulatedLines(string cmdLine)
    {
        var lower = cmdLine.ToLowerInvariant();
        if (lower.Contains("apt") || lower.Contains("upgrade") || lower.Contains("update"))
        {
            return new List<string>
            {
                "[INFO] Checking repositories for package updates...",
                "Hit:1 http://archive.ubuntu.com/ubuntu noble InRelease",
                "Hit:2 http://archive.ubuntu.com/ubuntu noble-updates InRelease",
                "Hit:3 http://security.ubuntu.com/ubuntu noble-security InRelease",
                "Reading package lists... Done",
                "Building dependency tree... Done",
                "[INFO] 3 packages will be upgraded: libssl3, linux-firmware, systemd",
                "Preparing to unpack .../libssl3_3.0.13-0ubuntu3.4_amd64.deb ...",
                "Unpacking libssl3:amd64 (3.0.13-0ubuntu3.4) over (3.0.13-0ubuntu3.3) ...",
                "Setting up libssl3:amd64 (3.0.13-0ubuntu3.4) ...",
                "Setting up systemd (255.4-1ubuntu8.4) ...",
                "Processing triggers for man-db (2.12.0-4build2) ...",
                "[SUCCESS] Package upgrade batch completed successfully."
            };
        }

        if (lower.Contains("reboot"))
        {
            return new List<string>
            {
                "[INFO] Initiating graceful system reboot...",
                "[INFO] Stopping running services and flushing disk buffers...",
                "[INFO] Sending SIGTERM to active processes...",
                "[INFO] System restart commencing now."
            };
        }

        return new List<string>
        {
            $"[INFO] Executing simulated command: {cmdLine}",
            $"[INFO] Target node environment initialized.",
            $"[SUCCESS] Execution finished without warnings."
        };
    }
}
