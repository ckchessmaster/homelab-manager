using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ControlPlane.Api.Storage.Configurations;

public class HostOsInventoryConfiguration : IEntityTypeConfiguration<HostOsInventory>
{
    public void Configure(EntityTypeBuilder<HostOsInventory> builder)
    {
        builder.ToTable("host_os_inventory");

        builder.HasKey(i => i.HostId);

        builder.Property(i => i.SourcesJson)
            .HasMaxLength(256)
            .IsRequired();

        builder.Property(i => i.OsDistro)
            .HasMaxLength(64);

        builder.Property(i => i.OsVersion)
            .HasMaxLength(64);

        builder.Property(i => i.OsCodename)
            .HasMaxLength(64);

        builder.Property(i => i.PayloadGzip)
            .IsRequired();

        builder.Property(i => i.Sha256)
            .HasMaxLength(64)
            .IsRequired();

        builder.Property(i => i.WarningsJson);

        builder.HasOne(i => i.Host)
            .WithOne()
            .HasForeignKey<HostOsInventory>(i => i.HostId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}