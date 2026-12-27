using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ControlPlane.Api.Storage.Configurations;

public class SecurityFindingConfiguration : IEntityTypeConfiguration<SecurityFinding>
{
    public void Configure(EntityTypeBuilder<SecurityFinding> builder)
    {
        builder.ToTable("security_findings");

        builder.HasKey(f => f.Id);

        builder.Property(f => f.AssetType)
            .HasMaxLength(30)
            .IsRequired();

        builder.Property(f => f.AssetId)
            .HasMaxLength(255)
            .IsRequired();

        builder.Property(f => f.AssetName)
            .HasMaxLength(255)
            .IsRequired();

        builder.Property(f => f.Severity)
            .HasMaxLength(20)
            .IsRequired();

        builder.Property(f => f.CveId)
            .HasMaxLength(64);

        builder.Property(f => f.AdvisoryId)
            .HasMaxLength(128);

        builder.Property(f => f.Title)
            .HasMaxLength(512)
            .IsRequired();

        builder.Property(f => f.PackageName)
            .HasMaxLength(255)
            .IsRequired();

        builder.Property(f => f.InstalledVersion)
            .HasMaxLength(128);

        builder.Property(f => f.FixedVersion)
            .HasMaxLength(128);

        builder.Property(f => f.Status)
            .HasMaxLength(20)
            .IsRequired();

        builder.Property(f => f.Source)
            .HasMaxLength(50)
            .IsRequired();

        builder.Property(f => f.Fingerprint)
            .HasMaxLength(512)
            .IsRequired();

        builder.Property(f => f.FindingType)
            .HasMaxLength(30)
            .IsRequired()
            .HasDefaultValue("vulnerability");

        builder.Property(f => f.CvssSource)
            .HasMaxLength(40);

        builder.Property(f => f.SuppressionReason)
            .HasMaxLength(500);

        builder.Property(f => f.ExposedHostnamesJson);

        builder.HasIndex(f => f.Fingerprint);

        builder.HasIndex(f => new { f.AssetType, f.AssetId });

        builder.HasIndex(f => f.Severity);

        builder.HasIndex(f => f.Status);

        builder.HasIndex(f => new { f.Status, f.IsKev, f.RiskScore });

        builder.HasIndex(f => f.FindingType);

        builder.HasIndex(f => f.IsInternetFacing);

        builder.HasIndex(f => f.CveId);
    }
}