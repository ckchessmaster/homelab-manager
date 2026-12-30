using Temporalio.Api.Enums.V1;
using Temporalio.Client;
using Temporalio.Client.Schedules;
using Temporalio.Exceptions;
using Microsoft.Extensions.Options;

namespace ControlPlane.Api.Features.Orchestration.Temporal.Scheduling;

/// <summary>
/// Default <see cref="ITemporalScheduleService"/> implementation backed by the Temporal
/// Schedule API (<c>ITemporalClient.CreateScheduleAsync</c> / <c>ScheduleHandle</c>).
/// When Temporal is disabled the client is not registered and every call degrades to a
/// structured debug log so unit tests and local dev never touch a server.
/// </summary>
public class TemporalScheduleService : ITemporalScheduleService
{
    private readonly ITemporalClient? _client;
    private readonly string _taskQueue;
    private readonly ILogger<TemporalScheduleService> _logger;

    public TemporalScheduleService(
        ITemporalClient? client,
        IOptions<TemporalOptions> options,
        ILogger<TemporalScheduleService> logger)
    {
        _client = client;
        _taskQueue = options.Value.TaskQueue;
        _logger = logger;
    }

    public async Task EnsureIntervalScheduleAsync(
        string scheduleId,
        string workflowType,
        object[] args,
        TimeSpan interval,
        bool paused,
        CancellationToken ct = default)
    {
        if (_client == null)
        {
            _logger.LogDebug(
                "Temporal client unavailable; skipping schedule ensure for '{ScheduleId}' (interval {Interval}, paused {Paused}).",
                scheduleId, interval, paused);
            return;
        }

        if (interval <= TimeSpan.Zero)
        {
            throw new ArgumentException("Schedule interval must be positive.", nameof(interval));
        }

        try
        {
            var handle = _client.GetScheduleHandle(scheduleId);

            ScheduleDescription? existing = null;
            try
            {
                existing = await handle.DescribeAsync(Rpc(ct));
            }
            catch (RpcException rpcEx) when (IsNotFound(rpcEx))
            {
                existing = null;
            }

            if (existing == null)
            {
                var schedule = BuildSchedule(workflowType, args, interval, paused);
                await _client.CreateScheduleAsync(scheduleId, schedule, new ScheduleOptions { Rpc = Rpc(ct) });
                _logger.LogInformation(
                    "Created Temporal schedule '{ScheduleId}' for workflow '{WorkflowType}' (interval {Interval}, paused {Paused}).",
                    scheduleId, workflowType, interval, paused);
                return;
            }

            var current = existing.Schedule;
            var currentInterval = current.Spec.Intervals is { Count: 1 } intervals ? intervals.First().Every : (TimeSpan?)null;
            var currentPaused = current.State?.Paused ?? false;

            if (currentInterval == interval && currentPaused == paused)
            {
                _logger.LogDebug("Temporal schedule '{ScheduleId}' already up to date.", scheduleId);
                return;
            }

            await handle.UpdateAsync(update =>
            {
                var currentSchedule = update.Description.Schedule;
                var updated = new Schedule(
                    currentSchedule.Action,
                    new ScheduleSpec { Intervals = [new ScheduleIntervalSpec(interval)] })
                {
                    Policy = new SchedulePolicy
                    {
                        Overlap = ScheduleOverlapPolicy.Skip,
                        PauseOnFailure = currentSchedule.Policy?.PauseOnFailure ?? false
                    },
                    State = new ScheduleState { Paused = paused, Note = currentSchedule.State?.Note }
                };
                return new ScheduleUpdate(updated);
            }, Rpc(ct));

            _logger.LogInformation(
                "Updated Temporal schedule '{ScheduleId}' (interval {OldInterval} -> {Interval}, paused {OldPaused} -> {Paused}).",
                scheduleId, currentInterval?.ToString() ?? "unset", interval, currentPaused, paused);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to ensure Temporal schedule '{ScheduleId}'.", scheduleId);
        }
    }

    public async Task PauseScheduleAsync(string scheduleId, string? note = null, CancellationToken ct = default)
    {
        if (_client == null)
        {
            _logger.LogDebug("Temporal client unavailable; skipping pause for schedule '{ScheduleId}'.", scheduleId);
            return;
        }

        try
        {
            await _client.GetScheduleHandle(scheduleId).PauseAsync(note ?? "Paused by ControlPlane", Rpc(ct));
            _logger.LogInformation("Paused Temporal schedule '{ScheduleId}'.", scheduleId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (RpcException ex) when (IsNotFound(ex))
        {
            _logger.LogDebug("Temporal schedule '{ScheduleId}' does not exist; nothing to pause.", scheduleId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to pause Temporal schedule '{ScheduleId}'.", scheduleId);
        }
    }

    public async Task DeleteScheduleAsync(string scheduleId, CancellationToken ct = default)
    {
        if (_client == null)
        {
            _logger.LogDebug("Temporal client unavailable; skipping delete for schedule '{ScheduleId}'.", scheduleId);
            return;
        }

        try
        {
            await _client.GetScheduleHandle(scheduleId).DeleteAsync(Rpc(ct));
            _logger.LogInformation("Deleted Temporal schedule '{ScheduleId}'.", scheduleId);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (RpcException ex) when (IsNotFound(ex))
        {
            _logger.LogDebug("Temporal schedule '{ScheduleId}' does not exist; nothing to delete.", scheduleId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to delete Temporal schedule '{ScheduleId}'.", scheduleId);
        }
    }

    private Schedule BuildSchedule(string workflowType, object[] args, TimeSpan interval, bool paused)
    {
        var action = ScheduleActionStartWorkflow.Create(
            workflowType,
            args,
            new WorkflowOptions($"schedule-{workflowType.ToLowerInvariant()}", _taskQueue));

        return new Schedule(action, new ScheduleSpec
        {
            Intervals = [new ScheduleIntervalSpec(interval)]
        })
        {
            Policy = new SchedulePolicy
            {
                Overlap = ScheduleOverlapPolicy.Skip,
                // Never let a failed run pause the whole schedule; failures surface via workflow errors.
                PauseOnFailure = false
            },
            State = new ScheduleState { Paused = paused }
        };
    }

    private static RpcOptions Rpc(CancellationToken ct) => new() { CancellationToken = ct };

    private static bool IsNotFound(RpcException ex) =>
        ex.Code == RpcException.StatusCode.NotFound;
}