using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Security;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;

namespace ControlPlane.Api.Features.Jobs;

public record ExecuteDebugCommandRequest(Guid HostId, string Command, string[]? Args, string? Shell = null);

public record StepLogDto(long Id, Guid JobId, long SequenceId, string StreamType, string LogLine, DateTimeOffset Timestamp);

public record JobDetailsDto(Guid Id, Guid TargetHostId, string Status, string? ActiveStep, DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt, string? FailureReason);

public static class StepLogQueryEndpoints
{
    public static IEndpointRouteBuilder MapJobLogEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/v1/jobs")
            .WithTags("Jobs & Logs");

        group.MapGet("/{id:guid}/logs", async (
            Guid id,
            ControlPlaneDbContext db,
            [FromQuery] long? fromSequenceId = null,
            CancellationToken cancellationToken = default) =>
        {
            var seq = fromSequenceId ?? 0;
            var logs = await db.StepLogs
                .AsNoTracking()
                .Where(l => l.JobId == id && l.SequenceId >= seq)
                .OrderBy(l => l.SequenceId)
                .Select(l => new StepLogDto(
                    l.Id,
                    l.JobId,
                    l.SequenceId,
                    l.StreamType,
                    l.LogLine,
                    l.Timestamp
                ))
                .ToListAsync(cancellationToken);

            return Results.Ok(logs);
        })
        .RequireAuthorization(AuthConstants.RequireViewer)
        .WithName("GetJobLogs")
        .WithSummary("Retrieve sequence-ordered console logs for a job");

        routes.MapPost("/api/v1/debug/execute-command", async (
            HttpContext http,
            [FromBody] ExecuteDebugCommandRequest request,
            ControlPlaneDbContext db,
            AgentConnectionManager connectionManager,
            CancellationToken cancellationToken) =>
        {
            if (string.IsNullOrWhiteSpace(request.Command))
            {
                return Results.BadRequest(new { message = "Command cannot be empty." });
            }

            // Normalize (trim + lowercase) BEFORE validation AND before the
            // envelope goes on the wire: the Go agent's shell switch is
            // case-sensitive, so forwarding an un-lowercased value silently
            // degraded to direct execution (review #7).
            var shell = NormalizeShell(request.Shell);
            var validShells = new[] { "direct", "powershell", "cmd", "sh", "bash" };
            if (shell is not null && !validShells.Contains(shell))
            {
                return Results.BadRequest(new { message = $"Invalid shell '{request.Shell}'. Valid shells: {string.Join(", ", validShells)}" });
            }

            var host = await db.Hosts.FindAsync(new object[] { request.HostId }, cancellationToken);
            if (host == null)
            {
                return Results.NotFound(new { message = $"Host {request.HostId} not found." });
            }

            if (!connectionManager.IsOnline(host.Id))
            {
                return Results.BadRequest(new { message = $"Agent for host '{host.Hostname}' is currently offline." });
            }

            // Redact any cpat_ tokens or --token arguments before persisting to ActiveStep
            var fullCmd = $"{request.Command} {string.Join(' ', request.Args ?? Array.Empty<string>())}".Trim();
            var redactedCmd = RedactSensitiveData(fullCmd);
            var activeStep = redactedCmd.Length > 100 ? redactedCmd[..97] + "..." : redactedCmd;

            var jobId = Guid.NewGuid();
            var job = new UpdateJob
            {
                Id = jobId,
                TargetHostId = host.Id,
                PipelineId = "adhoc-command",
                // Record the REAL authenticated actor (OIDC claim / scheme
                // marker) for auditability instead of a hardcoded label.
                InitiatedBy = ResolveActor(http),
                Status = "Running",
                ActiveStep = activeStep,
                StartedAt = DateTimeOffset.UtcNow
            };

            db.UpdateJobs.Add(job);
            await db.SaveChangesAsync(cancellationToken);

            var cmdEnvelope = new AgentCommandEnvelope
            {
                Type = "EXECUTE_COMMAND",
                JobId = jobId,
                Command = request.Command,
                Args = request.Args ?? Array.Empty<string>(),
                Shell = shell
            };

            var dispatched = await connectionManager.SendCommandAsync(host.Id, cmdEnvelope, cancellationToken);
            if (!dispatched)
            {
                job.Status = "Failed";
                job.FailureReason = "Failed to dispatch command to connected agent.";
                job.CompletedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(cancellationToken);
                return Results.StatusCode(StatusCodes.Status502BadGateway);
            }

            return Results.Accepted($"/api/v1/jobs/{jobId}", new
            {
                jobId,
                hostId = host.Id,
                command = request.Command,
                args = request.Args ?? Array.Empty<string>(),
                shell,
                status = "Running"
            });
        })
        .RequireAuthorization(AuthConstants.RequireAdmin)
        .WithName("ExecuteDebugCommand")
        .WithSummary("Dispatch an ad-hoc command to a connected host agent for live execution and streaming");

        return routes;
    }

    /// <summary>
    /// Normalizes a requested shell to the canonical lowercase allowlist form
    /// (null when absent/whitespace). Exposed internally for unit tests.
    /// </summary>
    internal static string? NormalizeShell(string? shell) =>
        string.IsNullOrWhiteSpace(shell) ? null : shell.Trim().ToLowerInvariant();

    // Redact cpat_ tokens and --token arguments from log output. The flag
    // pattern covers BOTH the space ('--token x') and equals ('--token=x')
    // forms so legacy (non-cpat_) token values are redacted too.
    private static readonly Regex TokenPattern = new(@"cpat_[A-Za-z0-9_-]{10,}", RegexOptions.Compiled);
    private static readonly Regex TokenFlagPattern = new(@"--token(?:\s+|=)\S*", RegexOptions.Compiled);

    /// <summary>
    /// Best-effort actor identity for audit trails: OIDC claim when present,
    /// otherwise the API-key/PAT scheme marker (mirrors AgentAuthEndpoints).
    /// </summary>
    private static string ResolveActor(HttpContext http) =>
        http.User.Identity?.Name
        ?? http.User.FindFirst("preferred_username")?.Value
        ?? http.User.FindFirst("email")?.Value
        ?? "Admin UI";

    internal static string RedactSensitiveData(string text)
    {
        text = TokenPattern.Replace(text, "[REDACTED_TOKEN]");
        text = TokenFlagPattern.Replace(text, "--token [REDACTED]");
        return text;
    }
}
