using HostEntity = ControlPlane.Api.Storage.Entities.Host;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ControlPlane.Api.Storage.Configurations;

public class HostConfiguration : IEntityTypeConfiguration<HostEntity>
{
    public void Configure(EntityTypeBuilder<HostEntity> builder)
    {
        builder.ToTable("hosts");

        builder.HasKey(h => h.Id);

        builder.Property(h => h.Hostname)
            .HasMaxLength(255)
            .IsRequired();

        builder.Property(h => h.FriendlyName)
            .HasMaxLength(255);

        builder.Property(h => h.IpAddress)
            .HasMaxLength(45)
            .IsRequired();

        builder.Property(h => h.OsFamily)
            .HasMaxLength(50)
            .IsRequired();

        builder.Property(h => h.TargetType)
            .HasMaxLength(50)
            .IsRequired();

        builder.HasIndex(h => h.Hostname)
            .IsUnique();

        builder.HasIndex(h => h.IpAddress)
            .IsUnique();

        builder.OwnsOne(h => h.Proxmox, p =>
        {
            p.Property(x => x.InstanceId)
                .HasColumnName("proxmox_instance_id")
                .HasMaxLength(100);

            p.Property(x => x.Node)
                .HasColumnName("proxmox_node")
                .HasMaxLength(100);

            p.Property(x => x.Vmid)
                .HasColumnName("proxmox_vmid");
        });

        builder.OwnsOne(h => h.Kubernetes, k =>
        {
            k.Property(x => x.ClusterId)
                .HasColumnName("k8s_cluster_id")
                .HasMaxLength(100);

            k.Property(x => x.NodeName)
                .HasColumnName("k8s_node_name")
                .HasMaxLength(255);
        });

        builder.OwnsOne(h => h.Idrac, i =>
        {
            i.Property(x => x.IpAddress)
                .HasColumnName("idrac_ip")
                .HasMaxLength(45);
        });

        builder.OwnsOne(h => h.NetworkPort, n =>
        {
            n.Property(x => x.SwitchMac)
                .HasColumnName("unifi_switch_mac")
                .HasMaxLength(17);

            n.Property(x => x.PortNumber)
                .HasColumnName("unifi_switch_port");
        });

        builder.OwnsOne(h => h.Agent, a =>
        {
            a.Property(x => x.Installed)
                .HasColumnName("agent_installed");

            a.Property(x => x.Version)
                .HasColumnName("agent_version")
                .HasMaxLength(30);

            a.Property(x => x.LastSeenAt)
                .HasColumnName("agent_last_seen_at");

            a.Property(x => x.PendingReboot)
                .HasColumnName("pending_reboot");

            a.Property(x => x.UpgradablePackagesCount)
                .HasColumnName("upgradable_packages_count");

            a.Property(x => x.SecurityPackagesCount)
                .HasColumnName("security_packages_count");

            a.Property(x => x.OsDistro)
                .HasColumnName("os_distro")
                .HasMaxLength(50);

            a.Property(x => x.OsVersion)
                .HasColumnName("os_version")
                .HasMaxLength(50);

            a.Property(x => x.OsCodename)
                .HasColumnName("os_codename")
                .HasMaxLength(50);

            a.Property(x => x.SecurityPackagesJson)
                .HasColumnName("security_packages_json");

            a.Property(x => x.LastSecurityScanAt)
                .HasColumnName("agent_last_security_scan_at");

            a.Property(x => x.SbomScanEnabled)
                .HasColumnName("agent_sbom_scan_enabled")
                .HasDefaultValue(true);

            a.Property(x => x.SbomExcludePatternsJson)
                .HasColumnName("agent_sbom_exclude_patterns_json");

            a.Property(x => x.SyftVersion)
                .HasColumnName("agent_syft_version")
                .HasMaxLength(64);

            a.Property(x => x.LastSbomUploadedAt)
                .HasColumnName("agent_sbom_last_uploaded_at");

            a.Property(x => x.LastSbomCollectAttemptAt)
                .HasColumnName("agent_sbom_last_collect_attempt_at");

            a.Property(x => x.LastSbomCollectStatus)
                .HasColumnName("agent_sbom_last_collect_status")
                .HasMaxLength(32);

            a.Property(x => x.LastSbomCollectError)
                .HasColumnName("agent_sbom_last_collect_error")
                .HasMaxLength(512);

            a.Property(x => x.LastSbomDynamicExcludesJson)
                .HasColumnName("agent_sbom_last_dynamic_excludes_json")
                .HasMaxLength(4096);

            // Per-host scoped auth token (Option A unified agent auth). The raw
            // token is NEVER persisted — only its SHA-256 hash + display prefix.
            a.Property(x => x.AgentTokenHash)
                .HasColumnName("agent_token_hash")
                .HasMaxLength(128);

            a.Property(x => x.AgentTokenPreviousHash)
                .HasColumnName("agent_token_previous_hash")
                .HasMaxLength(128);

            a.Property(x => x.AgentTokenPrefix)
                .HasColumnName("agent_token_prefix")
                .HasMaxLength(16);

            a.Property(x => x.AgentTokenIssuedAt)
                .HasColumnName("agent_token_issued_at");

            a.Property(x => x.AgentTokenRevokedAt)
                .HasColumnName("agent_token_revoked_at");

            a.Property(x => x.LastWsAuthMode)
                .HasColumnName("agent_last_ws_auth_mode")
                .HasMaxLength(32);

            a.Property(x => x.LastHttpAuthMode)
                .HasColumnName("agent_last_http_auth_mode")
                .HasMaxLength(32);

            a.Property(x => x.LastHttpUploadStatus)
                .HasColumnName("agent_last_http_upload_status");

            a.Property(x => x.LastHttpUploadAt)
                .HasColumnName("agent_last_http_upload_at");

            a.Property(x => x.LastHttpUploadError)
                .HasColumnName("agent_last_http_upload_error")
                .HasMaxLength(512);

            a.Property(x => x.AuthMismatchDetected)
                .HasColumnName("agent_auth_mismatch_detected")
                .HasDefaultValue(false);

            a.Property(x => x.DefenderTempExclusionStatus)
                .HasColumnName("agent_defender_temp_exclusion_status")
                .HasMaxLength(32);

            a.Property(x => x.LastOsInventoryAt)
                .HasColumnName("agent_last_os_inventory_at");

            a.Property(x => x.LastOsInventorySource)
                .HasColumnName("agent_last_os_inventory_source")
                .HasMaxLength(64);

            a.Property(x => x.LastOsInventoryCount)
                .HasColumnName("agent_last_os_inventory_count")
                .HasDefaultValue(0);

            a.Property(x => x.LastSbomRunId)
                .HasColumnName("agent_last_sbom_run_id");

            a.Property(x => x.LastSbomOverallStatus)
                .HasColumnName("agent_last_sbom_overall_status")
                .HasMaxLength(32);
        });

        builder.Property(h => h.HardwareInventoryJson)
            .HasColumnName("hardware_inventory");

        builder.Property(h => h.WindowsLicenseJson)
            .HasColumnName("windows_license");

        builder.HasMany(h => h.UpdateJobs)
            .WithOne(j => j.TargetHost)
            .HasForeignKey(j => j.TargetHostId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
