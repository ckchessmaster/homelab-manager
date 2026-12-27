using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ControlPlane.Api.Storage.Configurations;

public class CloudflareConfigConfiguration : IEntityTypeConfiguration<CloudflareConfig>
{
    public void Configure(EntityTypeBuilder<CloudflareConfig> builder)
    {
        builder.ToTable("cloudflare_config");

        builder.HasKey(c => c.Id);

        builder.Property(c => c.Id)
            .ValueGeneratedNever();

        builder.Property(c => c.EncryptedApiToken)
            .HasColumnType("text")
            .IsRequired();

        builder.Property(c => c.SyncIntervalMinutes)
            .HasDefaultValue(60)
            .IsRequired();

        builder.Property(c => c.TokenScopesJson)
            .HasColumnType("text");
    }
}
