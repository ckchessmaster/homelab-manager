using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Storage.Configurations;

public class ScriptRunConfiguration : IEntityTypeConfiguration<ScriptRun>
{
    public void Configure(EntityTypeBuilder<ScriptRun> builder)
    {
        builder.ToTable("script_runs");

        builder.HasKey(r => r.Id);

        builder.Property(r => r.ParentRunId);

        builder.Property(r => r.Title)
            .HasMaxLength(200)
            .IsRequired();

        builder.Property(r => r.Description)
            .HasMaxLength(2000);

        builder.Property(r => r.OsType)
            .HasMaxLength(16)
            .IsRequired();

        builder.Property(r => r.Shell)
            .HasMaxLength(16)
            .IsRequired();

        // ScriptBody is unbounded text (capped at 256 KiB by service validation).
        builder.Property(r => r.ScriptBody)
            .IsRequired();

        builder.Property(r => r.ScriptSha256)
            .HasMaxLength(64)
            .IsRequired();

        builder.Property(r => r.TimeoutSeconds)
            .IsRequired();

        builder.Property(r => r.MaxConcurrency)
            .IsRequired();

        builder.Property(r => r.StopOnFailureThreshold)
            .IsRequired();

        builder.Property(r => r.Status)
            .HasMaxLength(32)
            .IsRequired();

        builder.Property(r => r.CreatedBy)
            .HasMaxLength(200)
            .IsRequired();

        builder.Property(r => r.ApprovedBy)
            .HasMaxLength(200);

        builder.Property(r => r.CancelledBy)
            .HasMaxLength(200);

        builder.Property(r => r.CancelReason)
            .HasMaxLength(1000);

        // JSON arrays stored as JSON string columns (NOT provider-specific jsonb)
        // so Cluster (PostgreSQL) and Standby (SQLite) share the schema.
        builder.Property(r => r.LinkedFindingIdsJson);

        builder.Property(r => r.LinkedCveIdsJson);

        builder.Property(r => r.CreatedAt)
            .IsRequired();

        builder.HasIndex(r => new { r.Status, r.CreatedAt });
        builder.HasIndex(r => r.ScriptSha256);
        builder.HasIndex(r => r.ParentRunId);

        // Retry child runs reference their parent; deleting a parent must not
        // cascade away the child's own audit history.
        builder.HasOne<ScriptRun>()
            .WithMany()
            .HasForeignKey(r => r.ParentRunId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasMany(r => r.Hosts)
            .WithOne(h => h.ScriptRun)
            .HasForeignKey(h => h.ScriptRunId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public class ScriptRunHostConfiguration : IEntityTypeConfiguration<ScriptRunHost>
{
    public void Configure(EntityTypeBuilder<ScriptRunHost> builder)
    {
        builder.ToTable("script_run_hosts");

        builder.HasKey(h => h.Id);

        builder.Property(h => h.ScriptRunId)
            .IsRequired();

        builder.Property(h => h.HostId)
            .IsRequired();

        builder.Property(h => h.HostnameSnapshot)
            .HasMaxLength(255)
            .IsRequired();

        builder.Property(h => h.OsTypeSnapshot)
            .HasMaxLength(16)
            .IsRequired();

        builder.Property(h => h.Status)
            .HasMaxLength(32)
            .IsRequired();

        builder.Property(h => h.AgentJobId)
            .IsRequired();

        // Bounded previews (<= 64 KiB) — plain text columns.
        builder.Property(h => h.Stdout);
        builder.Property(h => h.Stderr);

        builder.Property(h => h.LogArchiveStatus)
            .HasMaxLength(32)
            .IsRequired();

        builder.Property(h => h.LogArchiveProvider)
            .HasMaxLength(16);

        builder.Property(h => h.StdoutArchiveKey)
            .HasMaxLength(512);

        builder.Property(h => h.StderrArchiveKey)
            .HasMaxLength(512);

        builder.Property(h => h.StdoutArchiveSha256)
            .HasMaxLength(64);

        builder.Property(h => h.StderrArchiveSha256)
            .HasMaxLength(64);

        builder.Property(h => h.LogArchiveError)
            .HasMaxLength(512);

        builder.Property(h => h.ErrorMessage)
            .HasMaxLength(2000);

        // One execution slot per (run, host): staging deduplicates target hosts.
        builder.HasIndex(h => new { h.ScriptRunId, h.HostId })
            .IsUnique();

        builder.HasIndex(h => h.HostId);
        builder.HasIndex(h => new { h.ScriptRunId, h.Status });

        // Host deletion cascades its remediation history (matches HostSbom /
        // HostSbomChunk conventions).
        builder.HasOne<HostEntity>()
            .WithMany()
            .HasForeignKey(h => h.HostId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}