using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ControlPlane.Api.Storage.Configurations;

public class PushSubscriptionConfiguration : IEntityTypeConfiguration<PushSubscription>
{
    public void Configure(EntityTypeBuilder<PushSubscription> builder)
    {
        builder.ToTable("push_subscriptions");

        builder.HasKey(s => s.Id);

        builder.Property(s => s.UserId)
            .HasMaxLength(200)
            .IsRequired();

        builder.HasIndex(s => s.UserId);

        builder.Property(s => s.UserName)
            .HasMaxLength(200)
            .IsRequired();

        builder.Property(s => s.DeviceLabel)
            .HasMaxLength(150)
            .IsRequired();

        builder.Property(s => s.Endpoint)
            .HasMaxLength(2048)
            .IsRequired();

        builder.HasIndex(s => s.Endpoint)
            .IsUnique();

        builder.Property(s => s.P256dh)
            .HasColumnName("p256dh")
            .HasMaxLength(256)
            .IsRequired();

        builder.Property(s => s.AuthEncrypted)
            .HasMaxLength(512)
            .IsRequired();

        builder.Property(s => s.NotifyWorkflowApproval)
            .IsRequired();

        builder.Property(s => s.NotifyWorkflowFailed)
            .IsRequired();

        builder.Property(s => s.NotifyHostOffline)
            .IsRequired();

        builder.Property(s => s.NotifyWorkflowCompleted)
            .IsRequired();

        builder.Property(s => s.NotifySecurityAlerts)
            .IsRequired();

        builder.Property(s => s.CreatedAt)
            .IsRequired();

        builder.Property(s => s.FailureCount)
            .IsRequired();
    }
}
