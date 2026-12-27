using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ControlPlane.Api.Storage.Configurations;

public class CloudflareZoneConfiguration : IEntityTypeConfiguration<CloudflareZone>
{
    public void Configure(EntityTypeBuilder<CloudflareZone> builder)
    {
        builder.ToTable("cloudflare_zones");

        builder.HasKey(z => z.Id);

        builder.Property(z => z.ZoneId)
            .HasMaxLength(64)
            .IsRequired();

        builder.Property(z => z.Name)
            .HasMaxLength(255)
            .IsRequired();

        builder.Property(z => z.Status)
            .HasMaxLength(40)
            .IsRequired();

        builder.Property(z => z.PlanName)
            .HasMaxLength(120);

        builder.Property(z => z.SslMode)
            .HasMaxLength(40);

        builder.Property(z => z.ExpectedTargetIpsJson)
            .HasColumnType("text");

        builder.Property(z => z.ExpectedExposureOverridesJson)
            .HasColumnType("text");

        builder.Property(z => z.EdgeMetricsJson)
            .HasColumnType("text");

        builder.Property(z => z.LastSyncError)
            .HasMaxLength(2048);

        builder.HasIndex(z => z.ZoneId).IsUnique();
        builder.HasIndex(z => z.Name);

        builder.HasMany(z => z.Snapshots)
            .WithOne(s => s.Zone)
            .HasForeignKey(s => s.ZoneId)
            .HasPrincipalKey(z => z.ZoneId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
