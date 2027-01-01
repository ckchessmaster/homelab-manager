using System.Text;
using System.Text.Json;
using ControlPlane.Api.Features.Agents.Models;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace ControlPlane.Api.Features.Agents.Messaging;

public class PostgresAgentMessageBus : IAgentMessageBus, IHostedService
{
    public const int MaxPgNotifyEnvelopeBytes = 7500;
    private readonly string _connectionString;
    private readonly ILogger<PostgresAgentMessageBus> _logger;
    private readonly NpgsqlDataSource _dataSource;
    private readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);
    private CancellationTokenSource? _listenerCts;
    private Task? _listenerTask;
    private int _stopped;

    public string PodId { get; }

    public event Func<AgentPresencePayload, Task>? OnPresenceReceived;
    public event Func<AgentCommandPayload, Task>? OnCommandReceived;
    public event Func<AgentRpcResponsePayload, Task>? OnRpcResponseReceived;
    public event Func<JobLogPayload, Task>? OnJobLogReceived;
    public event Func<JobStatusPayload, Task>? OnJobStatusReceived;
    public event Func<AgentEnrollTokenRelayPayload, Task>? OnEnrollTokenRelayReceived;
    public event Func<AgentEnrollTokenAckRelayPayload, Task>? OnEnrollTokenAckRelayReceived;

    public PostgresAgentMessageBus(
        string connectionString,
        ILogger<PostgresAgentMessageBus> logger)
    {
        _connectionString = connectionString;
        _logger = logger;

        var podName = Environment.GetEnvironmentVariable("POD_NAME")
            ?? Environment.GetEnvironmentVariable("HOSTNAME");
        PodId = !string.IsNullOrWhiteSpace(podName)
            ? podName
            : $"{Environment.MachineName}_{Guid.NewGuid():N}"[..12];

        var dataSourceBuilder = new NpgsqlDataSourceBuilder(_connectionString);
        _dataSource = dataSourceBuilder.Build();
    }

    public Task PublishPresenceAsync(Guid hostId, string state, CancellationToken ct = default)
        => PublishPresenceAsync(hostId, state, null, null, null, ct);

    public Task PublishPresenceAsync(
        Guid hostId,
        string state,
        string? bootId,
        string? sessionId,
        IReadOnlyList<string>? capabilities,
        CancellationToken ct = default)
        => PublishPresenceAsync(hostId, state, bootId, sessionId, capabilities, null, ct);

    public async Task PublishPresenceAsync(
        Guid hostId,
        string state,
        string? bootId,
        string? sessionId,
        IReadOnlyList<string>? capabilities,
        AgentMetrics? metrics,
        CancellationToken ct = default)
    {
        var envelope = BuildBoundedPresenceEnvelope(
            hostId,
            state,
            PodId,
            bootId,
            sessionId,
            capabilities,
            metrics,
            _jsonOptions,
            MaxPgNotifyEnvelopeBytes);
        await SendNotifyAsync(envelope, ct);
    }

    public static InterPodEnvelope BuildBoundedPresenceEnvelope(
        Guid hostId,
        string state,
        string podId,
        string? bootId,
        string? sessionId,
        IReadOnlyList<string>? capabilities,
        AgentMetrics? metrics,
        JsonSerializerOptions jsonOptions,
        int maxEnvelopeUtf8Bytes = MaxPgNotifyEnvelopeBytes)
    {
        InterPodEnvelope CreateEnvelope(AgentMetrics? candidateMetrics)
        {
            var payload = new AgentPresencePayload(
                hostId,
                state,
                podId,
                DateTimeOffset.UtcNow,
                bootId,
                sessionId,
                capabilities != null ? new List<string>(capabilities) : null,
                candidateMetrics);
            return new InterPodEnvelope("Presence", podId, JsonSerializer.Serialize(payload, jsonOptions), DateTimeOffset.UtcNow);
        }

        var envelope = CreateEnvelope(metrics);
        if (metrics == null || Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(envelope, jsonOptions)) <= maxEnvelopeUtf8Bytes)
        {
            return envelope;
        }

        // Preserve aggregate CPU/RAM/Disk/GPU metrics while trimming per-GPU details if pg_notify limit would be exceeded
        if (metrics.Gpus is { Count: > 0 })
        {
            var trimmed = new AgentMetrics
            {
                CpuUsagePct = metrics.CpuUsagePct,
                MemoryUsagePct = metrics.MemoryUsagePct,
                DiskFreePct = metrics.DiskFreePct,
                GpuUsagePct = metrics.GpuUsagePct,
                GpuMemoryUsagePct = metrics.GpuMemoryUsagePct,
                GpuTemperatureCelsius = metrics.GpuTemperatureCelsius,
                Gpus = new List<AgentGpuMetrics>(metrics.Gpus)
            };

            while (trimmed.Gpus.Count > 0 &&
                   Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(CreateEnvelope(trimmed), jsonOptions)) > maxEnvelopeUtf8Bytes)
            {
                trimmed.Gpus.RemoveAt(trimmed.Gpus.Count - 1);
            }

            if (trimmed.Gpus.Count == 0)
            {
                trimmed.Gpus = null;
            }

            envelope = CreateEnvelope(trimmed);
            if (Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(envelope, jsonOptions)) <= maxEnvelopeUtf8Bytes)
            {
                return envelope;
            }
        }

        return CreateEnvelope(null);
    }

    public async Task PublishCommandAsync(Guid targetHostId, AgentCommandEnvelope command, CancellationToken ct = default)
    {
        var payload = new AgentCommandPayload(targetHostId, command, PodId);
        var envelope = new InterPodEnvelope("Command", PodId, JsonSerializer.Serialize(payload, _jsonOptions), DateTimeOffset.UtcNow);
        await SendNotifyAsync(envelope, ct);
    }

    public async Task PublishRpcResponseAsync(Guid hostId, AgentDetachedCommandResponse response, CancellationToken ct = default)
    {
        var envelope = BuildBoundedRpcResponseEnvelope(hostId, response, PodId, _jsonOptions, MaxPgNotifyEnvelopeBytes);
        await SendNotifyAsync(envelope, ct);
    }

    public static InterPodEnvelope BuildBoundedRpcResponseEnvelope(
        Guid hostId,
        AgentDetachedCommandResponse response,
        string podId,
        JsonSerializerOptions jsonOptions,
        int maxEnvelopeUtf8Bytes = MaxPgNotifyEnvelopeBytes)
    {
        InterPodEnvelope CreateEnvelope(AgentDetachedCommandResponse candidate)
        {
            var payload = new AgentRpcResponsePayload(candidate.RequestId, hostId, candidate, podId);
            return new InterPodEnvelope("RpcResponse", podId, JsonSerializer.Serialize(payload, jsonOptions), DateTimeOffset.UtcNow);
        }

        var envelope = CreateEnvelope(response);
        if (Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(envelope, jsonOptions)) <= maxEnvelopeUtf8Bytes)
        {
            return envelope;
        }

        const string truncationSuffix = "... [truncated for bus]";
        var bounded = new AgentDetachedCommandResponse
        {
            Type = response.Type,
            NodeId = response.NodeId,
            RequestId = response.RequestId,
            JobId = response.JobId,
            Accepted = response.Accepted,
            AlreadyStarted = response.AlreadyStarted,
            State = response.State,
            ExitCode = response.ExitCode,
            NextLogOffset = response.NextLogOffset,
            Error = response.Error != null && response.Error.Length > 512
                ? response.Error[..512] + truncationSuffix
                : response.Error,
            Lines = response.Lines != null ? new List<string>(response.Lines) : null
        };

        if (bounded.Lines != null && bounded.Lines.Count > 0)
        {
            // First cap individual oversized lines so one huge line doesn't blow the 8KB pg_notify limit
            for (var i = 0; i < bounded.Lines.Count; i++)
            {
                if (bounded.Lines[i].Length > 1024)
                {
                    bounded.Lines[i] = bounded.Lines[i][..1024] + truncationSuffix;
                }
            }

            envelope = CreateEnvelope(bounded);
            while (bounded.Lines.Count > 0 &&
                   Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(envelope, jsonOptions)) > maxEnvelopeUtf8Bytes)
            {
                if (bounded.Lines.Count == 1)
                {
                    var line = bounded.Lines[0];
                    if (line.Length > 128)
                    {
                        bounded.Lines[0] = line[..(line.Length / 2)] + truncationSuffix;
                    }
                    else
                    {
                        bounded.Lines.Clear();
                    }
                }
                else
                {
                    // Drop trailing lines until the serialized outer envelope fits safely under pg_notify's 8000-byte limit
                    var removeCount = Math.Max(1, bounded.Lines.Count / 4);
                    bounded.Lines.RemoveRange(bounded.Lines.Count - removeCount, removeCount);
                }

                envelope = CreateEnvelope(bounded);
            }
        }
        else
        {
            envelope = CreateEnvelope(bounded);
        }

        return envelope;
    }

    public async Task PublishJobLogAsync(Guid jobId, long sequenceId, string streamType, string logLine, DateTimeOffset timestamp, CancellationToken ct = default)
    {
        // Guard against PostgreSQL 8000-byte notification limit
        var safeLine = logLine.Length > 6500 ? logLine[..6500] + " [truncated for bus]" : logLine;
        var payload = new JobLogPayload(jobId, sequenceId, streamType, safeLine, timestamp);
        var envelope = new InterPodEnvelope("JobLog", PodId, JsonSerializer.Serialize(payload, _jsonOptions), DateTimeOffset.UtcNow);
        await SendNotifyAsync(envelope, ct);
    }

    public async Task PublishJobStatusAsync(Guid jobId, string status, string? activeStep, CancellationToken ct = default)
    {
        var payload = new JobStatusPayload(jobId, status, activeStep);
        var envelope = new InterPodEnvelope("JobStatus", PodId, JsonSerializer.Serialize(payload, _jsonOptions), DateTimeOffset.UtcNow);
        await SendNotifyAsync(envelope, ct);
    }

    /// <summary>
    /// Publishes an ENCRYPTED ENROLL_TOKEN relay for the replica holding the
    /// agent's WebSocket. SECURITY: the payload carries only the
    /// enc:v1:... envelope — never a plaintext token — and nothing from it is
    /// ever logged. The envelope is far below MaxPgNotifyEnvelopeBytes
    /// (encrypted cpat_ token ≈ 120 chars); the size guard fails closed
    /// (skip publish => origin pod times out and rolls back) rather than
    /// letting PostgreSQL reject an oversized notification.
    /// </summary>
    public async Task PublishEnrollTokenRelayAsync(AgentEnrollTokenRelayPayload payload, CancellationToken ct = default)
    {
        var envelope = new InterPodEnvelope("EnrollTokenRelay", PodId, JsonSerializer.Serialize(payload, _jsonOptions), DateTimeOffset.UtcNow);
        if (!EnsureWithinNotifyLimit(envelope, "EnrollTokenRelay"))
        {
            return;
        }
        await SendNotifyAsync(envelope, ct);
    }

    /// <summary>
    /// Publishes the agent's ENROLL_TOKEN_ACK staging outcome back to the
    /// origin pod. Status/error only — no token material, nothing logged.
    /// </summary>
    public async Task PublishEnrollTokenAckRelayAsync(AgentEnrollTokenAckRelayPayload payload, CancellationToken ct = default)
    {
        var envelope = new InterPodEnvelope("EnrollTokenAckRelay", PodId, JsonSerializer.Serialize(payload, _jsonOptions), DateTimeOffset.UtcNow);
        if (!EnsureWithinNotifyLimit(envelope, "EnrollTokenAckRelay"))
        {
            return;
        }
        await SendNotifyAsync(envelope, ct);
    }

    /// <summary>
    /// Defensive pg_notify size guard: returns false (and logs a
    /// payload-free warning) when the serialized envelope would exceed
    /// PostgreSQL's 8000-byte notification limit.
    /// </summary>
    private bool EnsureWithinNotifyLimit(InterPodEnvelope envelope, string type)
    {
        var size = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(envelope, _jsonOptions));
        if (size > MaxPgNotifyEnvelopeBytes)
        {
            // Never log the envelope/payload contents (they may carry secrets).
            _logger.LogWarning(
                "Skipping inter-pod {Type} notification: envelope size {SizeBytes} bytes exceeds limit {LimitBytes}",
                type, size, MaxPgNotifyEnvelopeBytes);
            return false;
        }
        return true;
    }

    private async Task SendNotifyAsync(InterPodEnvelope envelope, CancellationToken ct)
    {
        try
        {
            var json = JsonSerializer.Serialize(envelope, _jsonOptions);
            await using var cmd = _dataSource.CreateCommand("SELECT pg_notify(@channel, @payload)");
            cmd.Parameters.AddWithValue("channel", AgentBusChannels.ControlPlaneBus);
            cmd.Parameters.AddWithValue("payload", json);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to publish inter-pod notification {Type} from pod {PodId}", envelope.Type, PodId);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _stopped, 0);
        _logger.LogInformation("Starting PostgreSQL inter-pod bus listener on pod {PodId}...", PodId);
        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _listenerCts, cts);
        previous?.Dispose();
        _listenerTask = ListenLoopAsync(cts.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }

        _logger.LogInformation("Stopping PostgreSQL inter-pod bus listener on pod {PodId}...", PodId);
        var cts = Interlocked.Exchange(ref _listenerCts, null);
        if (cts != null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            catch (AggregateException ex)
            {
                _logger.LogDebug(ex, "Ignored cancellation callback error while stopping PostgreSQL bus listener on pod {PodId}", PodId);
            }

            if (_listenerTask != null)
            {
                try
                {
                    await Task.WhenAny(_listenerTask, Task.Delay(2000, cancellationToken));
                }
                catch { }
            }

            try
            {
                cts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
        await _dataSource.DisposeAsync();
    }

    private async Task ListenLoopAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var conn = new NpgsqlConnection(_connectionString);
                await conn.OpenAsync(stoppingToken);

                conn.Notification += async (sender, args) =>
                {
                    try
                    {
                        if (args.Channel == AgentBusChannels.ControlPlaneBus && !string.IsNullOrWhiteSpace(args.Payload))
                        {
                            await HandleIncomingPayloadAsync(args.Payload, stoppingToken);
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Error handling incoming inter-pod message");
                    }
                };

                await using (var cmd = new NpgsqlCommand($"LISTEN {AgentBusChannels.ControlPlaneBus}", conn))
                {
                    await cmd.ExecuteNonQueryAsync(stoppingToken);
                }

                _logger.LogInformation("Listening on PostgreSQL channel '{Channel}' (Pod: {PodId})", AgentBusChannels.ControlPlaneBus, PodId);

                while (!stoppingToken.IsCancellationRequested)
                {
                    await conn.WaitAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "PostgreSQL listener connection interrupted; reconnecting in 5s...");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task HandleIncomingPayloadAsync(string rawJson, CancellationToken ct)
    {
        var envelope = JsonSerializer.Deserialize<InterPodEnvelope>(rawJson, _jsonOptions);
        if (envelope == null || envelope.OriginPodId == PodId)
        {
            // Ignore messages from this own pod to avoid feedback loops
            return;
        }

        switch (envelope.Type)
        {
            case "Presence":
                var presence = JsonSerializer.Deserialize<AgentPresencePayload>(envelope.PayloadJson, _jsonOptions);
                if (presence != null)
                {
                    await InvokeAllAsync(OnPresenceReceived, presence);
                }
                break;

            case "Command":
                var cmd = JsonSerializer.Deserialize<AgentCommandPayload>(envelope.PayloadJson, _jsonOptions);
                if (cmd != null)
                {
                    await InvokeAllAsync(OnCommandReceived, cmd);
                }
                break;

            case "RpcResponse":
                var rpc = JsonSerializer.Deserialize<AgentRpcResponsePayload>(envelope.PayloadJson, _jsonOptions);
                if (rpc != null)
                {
                    await InvokeAllAsync(OnRpcResponseReceived, rpc);
                }
                break;

            case "JobLog":
                var log = JsonSerializer.Deserialize<JobLogPayload>(envelope.PayloadJson, _jsonOptions);
                if (log != null)
                {
                    await InvokeAllAsync(OnJobLogReceived, log);
                }
                break;

            case "JobStatus":
                var status = JsonSerializer.Deserialize<JobStatusPayload>(envelope.PayloadJson, _jsonOptions);
                if (status != null)
                {
                    await InvokeAllAsync(OnJobStatusReceived, status);
                }
                break;

            case "EnrollTokenRelay":
                // Encrypted ENROLL_TOKEN relay: the payload itself carries an
                // enc:v1: ciphertext — never log PayloadJson (it may hold a
                // secret envelope) on any error path below.
                var enrollRelay = JsonSerializer.Deserialize<AgentEnrollTokenRelayPayload>(envelope.PayloadJson, _jsonOptions);
                if (enrollRelay != null)
                {
                    await InvokeAllAsync(OnEnrollTokenRelayReceived, enrollRelay);
                }
                break;

            case "EnrollTokenAckRelay":
                var enrollAck = JsonSerializer.Deserialize<AgentEnrollTokenAckRelayPayload>(envelope.PayloadJson, _jsonOptions);
                if (enrollAck != null)
                {
                    await InvokeAllAsync(OnEnrollTokenAckRelayReceived, enrollAck);
                }
                break;
        }
    }

    private static async Task InvokeAllAsync<T>(Func<T, Task>? handler, T payload)
    {
        if (handler == null) return;
        foreach (var d in handler.GetInvocationList().Cast<Func<T, Task>>())
        {
            await d(payload);
        }
    }
}
