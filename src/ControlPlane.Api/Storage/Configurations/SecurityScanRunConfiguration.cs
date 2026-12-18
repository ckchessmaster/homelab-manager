using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ControlPlane.Api.Storage.Configurations;

public class SecurityScanRunConfiguration : IEntityTypeConfiguration<SecurityScanRun>
{
    public void Configure(EntityTypeBuilder<SecurityScanRun> builder)
    {
        builder.ToTable("security_scan_runs");

        builder.HasKey(r => r.Id);

        builder.Property(r => r.Status)
            .HasMaxLength(20)
            .IsRequired();

        builder.Property(r => r.TriggeredBy)
            .HasMaxLength(20)
            .IsRequired();

        builder.Property(r => r.Scope)
            .HasMaxLength(20)
            .IsRequired();

        builder.Property(r => r.Error)
            .HasMaxLength(2048);

        builder.HasIndex(r => r.StartedAt);
    }
}