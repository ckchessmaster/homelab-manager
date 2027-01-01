using HostEntity = ControlPlane.Api.Storage.Entities.Host;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;

namespace ControlPlane.Api.Storage;

public class ControlPlaneDbContext : DbContext
{
    public ControlPlaneDbContext(DbContextOptions<ControlPlaneDbContext> options)
        : base(options)
    {
    }

    public DbSet<HostEntity> Hosts => Set<HostEntity>();

    public DbSet<UpdateJob> UpdateJobs => Set<UpdateJob>();

    public DbSet<StepLog> StepLogs => Set<StepLog>();

    public DbSet<ClusterLease> ClusterLeases => Set<ClusterLease>();

    public DbSet<SystemSetting> SystemSettings => Set<SystemSetting>();

    public DbSet<ApiToken> ApiTokens => Set<ApiToken>();

    public DbSet<PushSubscription> PushSubscriptions => Set<PushSubscription>();

    public DbSet<SecurityScanRun> SecurityScanRuns => Set<SecurityScanRun>();

    public DbSet<SecurityFinding> SecurityFindings => Set<SecurityFinding>();

    public DbSet<SecuritySuppressionRule> SecuritySuppressionRules => Set<SecuritySuppressionRule>();

    public DbSet<HostSbom> HostSboms => Set<HostSbom>();

    public DbSet<HostSbomChunk> HostSbomChunks => Set<HostSbomChunk>();

    public DbSet<HostOsInventory> HostOsInventories => Set<HostOsInventory>();

    public DbSet<CloudflareConfig> CloudflareConfigs => Set<CloudflareConfig>();

    public DbSet<CloudflareZone> CloudflareZones => Set<CloudflareZone>();

    public DbSet<CloudflareSnapshot> CloudflareSnapshots => Set<CloudflareSnapshot>();

    public DbSet<AuthentikConfig> AuthentikConfigs => Set<AuthentikConfig>();

    public DbSet<AuthentikSnapshot> AuthentikSnapshots => Set<AuthentikSnapshot>();

    public DbSet<AuthentikAppCache> AuthentikAppsCache => Set<AuthentikAppCache>();

    public DbSet<AuthentikDriftRule> AuthentikDriftRules => Set<AuthentikDriftRule>();

    public DbSet<NetworkDriftFinding> NetworkDriftFindings => Set<NetworkDriftFinding>();

    public DbSet<ScriptRun> ScriptRuns => Set<ScriptRun>();

    public DbSet<ScriptRunHost> ScriptRunHosts => Set<ScriptRunHost>();

    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        base.OnConfiguring(optionsBuilder);
        optionsBuilder.ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.RelationalEventId.OptionalDependentWithoutIdentifyingPropertyWarning));
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.HasDefaultSchema("controlplane");

        modelBuilder.ApplyConfigurationsFromAssembly(typeof(ControlPlaneDbContext).Assembly);
    }
}
