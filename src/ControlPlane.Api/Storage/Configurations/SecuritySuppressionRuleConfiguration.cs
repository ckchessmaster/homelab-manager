using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ControlPlane.Api.Storage.Configurations;

public class SecuritySuppressionRuleConfiguration : IEntityTypeConfiguration<SecuritySuppressionRule>
{
    public void Configure(EntityTypeBuilder<SecuritySuppressionRule> builder)
    {
        builder.ToTable("security_suppression_rules");

        builder.HasKey(r => r.Id);

        builder.Property(r => r.MatchType)
            .HasMaxLength(30)
            .IsRequired();

        builder.Property(r => r.MatchValue)
            .HasMaxLength(512)
            .IsRequired();

        builder.Property(r => r.AssetId)
            .HasMaxLength(255);

        builder.Property(r => r.Reason)
            .HasMaxLength(500)
            .IsRequired();

        builder.Property(r => r.CreatedBy)
            .HasMaxLength(128)
            .IsRequired();

        builder.HasIndex(r => new { r.IsActive, r.MatchType });
    }
}