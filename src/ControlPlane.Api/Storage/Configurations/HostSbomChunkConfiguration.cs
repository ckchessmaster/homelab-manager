using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ControlPlane.Api.Storage.Configurations;

public class HostSbomChunkConfiguration : IEntityTypeConfiguration<HostSbomChunk>
{
    public void Configure(EntityTypeBuilder<HostSbomChunk> builder)
    {
        builder.ToTable("host_sbom_chunks");

        builder.HasKey(c => c.Id);

        builder.Property(c => c.ChunkId)
            .HasMaxLength(128)
            .IsRequired();

        builder.Property(c => c.RootPath)
            .HasMaxLength(512)
            .IsRequired();

        builder.Property(c => c.Status)
            .HasMaxLength(32)
            .IsRequired();

        builder.Property(c => c.SampleWarningsJson);

        builder.Property(c => c.ErrorSummary)
            .HasMaxLength(512);

        builder.Property(c => c.SyftVersion)
            .HasMaxLength(64);

        builder.Property(c => c.DynamicExcludesJson);

        builder.Property(c => c.DefenderExclusionStatus)
            .HasMaxLength(32);

        builder.Property(c => c.Sha256)
            .HasMaxLength(64);

        // Portable across PostgreSQL and SQLite: blobs are byte[], JSON is text.
        builder.Property(c => c.ContentGzip);

        builder.HasIndex(c => new { c.HostId, c.RunId });

        builder.HasIndex(c => new { c.HostId, c.ChunkId });

        builder.HasOne(c => c.Host)
            .WithMany()
            .HasForeignKey(c => c.HostId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}