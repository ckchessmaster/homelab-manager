using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ControlPlane.Api.Storage.Configurations;

public class HostSbomConfiguration : IEntityTypeConfiguration<HostSbom>
{
    public void Configure(EntityTypeBuilder<HostSbom> builder)
    {
        builder.ToTable("host_sboms");

        builder.HasKey(s => s.HostId);

        builder.Property(s => s.Format)
            .HasMaxLength(40)
            .IsRequired();

        builder.Property(s => s.Generator)
            .HasMaxLength(64);

        builder.Property(s => s.ContentGzip)
            .IsRequired();

        builder.Property(s => s.Sha256)
            .HasMaxLength(64)
            .IsRequired();

        builder.HasOne(s => s.Host)
            .WithOne()
            .HasForeignKey<HostSbom>(s => s.HostId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}