using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ControlPlane.Api.Storage.Configurations;

public class CloudflareSnapshotConfiguration : IEntityTypeConfiguration<CloudflareSnapshot>
{
    public void Configure(EntityTypeBuilder<CloudflareSnapshot> builder)
    {
        builder.ToTable("cloudflare_snapshots");

        builder.HasKey(s => s.Id);

        builder.Property(s => s.ZoneId)
            .HasMaxLength(64)
            .IsRequired();

        builder.Property(s => s.Trigger)
            .HasMaxLength(32)
            .IsRequired();

        builder.Property(s => s.InitiatedBy)
            .HasMaxLength(128);

        builder.Property(s => s.RecordsJson)
            .HasColumnType("text")
            .IsRequired();

        builder.Property(s => s.ZoneStateJson)
            .HasColumnType("text")
            .IsRequired();

        builder.Property(s => s.EdgeMetricsJson)
            .HasColumnType("text");

        builder.Property(s => s.ContentHash)
            .HasMaxLength(64)
            .IsRequired();

        builder.HasIndex(s => new { s.ZoneId, s.CapturedAt })
            .IsDescending(false, true);
    }
}
