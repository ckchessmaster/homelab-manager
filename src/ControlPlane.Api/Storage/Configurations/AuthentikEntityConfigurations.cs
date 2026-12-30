using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ControlPlane.Api.Storage.Configurations;

public class AuthentikConfigConfiguration : IEntityTypeConfiguration<AuthentikConfig>
{
    public void Configure(EntityTypeBuilder<AuthentikConfig> builder)
    {
        builder.ToTable("authentik_config");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
        builder.Property(e => e.BaseUrl).IsRequired();
        builder.Property(e => e.IssuerUrlTemplate).IsRequired();
        builder.Property(e => e.ReadTokenEncrypted).IsRequired();
        builder.Property(e => e.DefaultScopeMappingsJson).IsRequired().HasDefaultValue("[]");
        builder.Property(e => e.SyncIntervalMinutes).HasDefaultValue(60);
        builder.Property(e => e.CertWarnDays).HasDefaultValue(30);
        builder.Property(e => e.CertCriticalDays).HasDefaultValue(7);
        builder.Property(e => e.FailedLoginThreshold).HasDefaultValue(25);
    }
}

public class AuthentikSnapshotConfiguration : IEntityTypeConfiguration<AuthentikSnapshot>
{
    public void Configure(EntityTypeBuilder<AuthentikSnapshot> builder)
    {
        builder.ToTable("authentik_snapshots");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Trigger).IsRequired().HasDefaultValue("scheduled");
        builder.Property(e => e.Status).IsRequired();
        builder.Property(e => e.OutpostSummaryJson).IsRequired().HasDefaultValue("[]");
        builder.Property(e => e.CertSummaryJson).IsRequired().HasDefaultValue("[]");
        builder.Property(e => e.EventMetricsJson).IsRequired().HasDefaultValue("{}");
    }
}

public class AuthentikAppCacheConfiguration : IEntityTypeConfiguration<AuthentikAppCache>
{
    public void Configure(EntityTypeBuilder<AuthentikAppCache> builder)
    {
        builder.ToTable("authentik_apps_cache");
        builder.HasKey(e => e.AppSlug);
        builder.Property(e => e.AppPk).IsRequired();
        builder.Property(e => e.Name).IsRequired();
        builder.Property(e => e.RedirectUrisJson).IsRequired().HasDefaultValue("[]");
        builder.Property(e => e.ScopeNamesJson).IsRequired().HasDefaultValue("[]");
        builder.Property(e => e.BoundGroupsJson).IsRequired().HasDefaultValue("[]");
        builder.HasOne<AuthentikSnapshot>()
            .WithMany()
            .HasForeignKey(e => e.SnapshotId)
            .OnDelete(DeleteBehavior.SetNull);
    }
}

public class AuthentikDriftRuleConfiguration : IEntityTypeConfiguration<AuthentikDriftRule>
{
    public void Configure(EntityTypeBuilder<AuthentikDriftRule> builder)
    {
        builder.ToTable("authentik_drift_rules");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.RuleType).IsRequired();
        builder.Property(e => e.MatchPattern).IsRequired();
        builder.HasIndex(e => new { e.RuleType, e.MatchPattern }).IsUnique();
    }
}

public class NetworkDriftFindingConfiguration : IEntityTypeConfiguration<NetworkDriftFinding>
{
    public void Configure(EntityTypeBuilder<NetworkDriftFinding> builder)
    {
        builder.ToTable("network_drift_findings");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Source).IsRequired();
        builder.Property(e => e.Category).IsRequired();
        builder.Property(e => e.Severity).IsRequired();
        builder.Property(e => e.Evidence).IsRequired();
        builder.Property(e => e.Recommendation).IsRequired();
        builder.HasIndex(e => new { e.Source, e.Severity });
    }
}
