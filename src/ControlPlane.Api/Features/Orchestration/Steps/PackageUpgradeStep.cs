namespace ControlPlane.Api.Features.Orchestration;

public class PackageUpgradeStep : IJobStep
{
    public string StepName => "Package Upgrade Execution";

    public async Task<JobStepResult> ExecuteAsync(JobExecutionContext context, CancellationToken ct)
    {
        // Shared with the Temporal AgentActivities path so both orchestrators dispatch the
        // exact same upgrade command (and emit identical progress logs).
        var (command, args) = UpgradeCommandBuilder.Build(context.TargetHost.OsFamily);

        await context.EmitLogAsync("system", $"Executing package upgrade via {command} {string.Join(' ', args)}", ct);

        var result = await context.CommandExecutor.ExecuteCommandAsync(
            context.HostId,
            context.JobId,
            command,
            args,
            ct
        );

        if (!result.Success)
        {
            return JobStepResult.Failed(
                $"Package upgrade failed with exit code {result.ExitCode}: {result.ErrorMessage ?? "unknown error"}"
            );
        }

        return JobStepResult.Succeeded("Package upgrade completed successfully.", targetState: UpdateJobState.Verifying);
    }

    public async Task RollbackAsync(JobExecutionContext context, CancellationToken ct)
    {
        await context.EmitLogAsync(
            "system",
            "Package upgrade rollback: relying on hypervisor snapshot restoration if available.",
            ct
        );
    }
}
