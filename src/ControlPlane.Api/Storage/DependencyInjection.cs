using ControlPlane.Api.Features.Agents.Messaging;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ControlPlane.Api.Storage;

public static class DependencyInjection
{
    public static IServiceCollection AddControlPlaneStorage(this IServiceCollection services, IConfiguration config)
    {
        var isStandby = config.GetValue<bool>("STANDBY_MODE", false);
        string? resolvedPgConnString = null;
        if (!isStandby)
        {
            try
            {
                resolvedPgConnString = ResolvePostgresConnectionString(config);
            }
            catch
            {
                // In fallback or test environments where connection string is absent
            }
        }

        services.AddDbContext<ControlPlaneDbContext>(options =>
        {
            if (isStandby)
            {
                var dbPath = config.GetValue<string>("STANDBY_DB_PATH");
                if (string.IsNullOrWhiteSpace(dbPath))
                {
                    try
                    {
                        var defaultDir = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                            ".controlplane");
                        Directory.CreateDirectory(defaultDir);
                        dbPath = Path.Combine(defaultDir, "standby-state.db");
                    }
                    catch
                    {
                        var fallbackDir = Path.Combine(Path.GetTempPath(), "controlplane");
                        Directory.CreateDirectory(fallbackDir);
                        dbPath = Path.Combine(fallbackDir, "standby-state.db");
                    }
                }
                else
                {
                    var directory = Path.GetDirectoryName(dbPath);
                    if (!string.IsNullOrEmpty(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }
                }

                options.UseSqlite($"Data Source={dbPath}")
                    .UseSnakeCaseNamingConvention();
            }
            else
            {
                if (string.IsNullOrWhiteSpace(resolvedPgConnString))
                {
                    throw new InvalidOperationException("Connection string 'ControlPlaneDatabase' or 'PostgresDatabase' not found. Ensure Aspire has referenced the database resource or provide ConnectionStrings:ControlPlaneDatabase.");
                }

                options.UseNpgsql(resolvedPgConnString, npgsql =>
                {
                    npgsql.EnableRetryOnFailure(10, TimeSpan.FromSeconds(30), null);
                }).UseSnakeCaseNamingConvention();
            }
        });

        if (isStandby || string.IsNullOrWhiteSpace(resolvedPgConnString))
        {
            services.AddSingleton<IAgentMessageBus, InMemoryAgentMessageBus>();
        }
        else
        {
            services.AddSingleton<IAgentMessageBus>(sp =>
            {
                var logger = sp.GetRequiredService<ILogger<PostgresAgentMessageBus>>();
                return new PostgresAgentMessageBus(resolvedPgConnString, logger);
            });
            services.AddHostedService<PostgresAgentMessageBusHostedService>();
        }

        return services;
    }

    public static string ResolvePostgresConnectionString(IConfiguration config)
    {
        var connectionString = config.GetConnectionString("ControlPlaneDatabase")
            ?? config.GetConnectionString("PostgresDatabase");

        var uri = config["uri"] ?? config["URI"] ?? config["DATABASE_URL"] ?? config["POSTGRES_URL"];

        var explicitHost = config["Database:Host"]
            ?? config["Database__Host"]
            ?? config["Database:Server"]
            ?? config["Database__Server"]
            ?? config["DB_HOST"]
            ?? config["POSTGRES_HOST"]
            ?? config["host"]
            ?? config["HOST"];

        var explicitPort = config["Database:Port"]
            ?? config["Database__Port"]
            ?? config["DB_PORT"]
            ?? config["POSTGRES_PORT"]
            ?? config["port"]
            ?? config["PORT"];

        var explicitDb = config["Database:Database"]
            ?? config["Database__Database"]
            ?? config["Database:Name"]
            ?? config["Database__Name"]
            ?? config["DB_NAME"]
            ?? config["POSTGRES_DB"]
            ?? config["dbname"]
            ?? config["DBNAME"]
            ?? config["database"]
            ?? config["DATABASE"];

        var explicitUser = config["Database:Username"]
            ?? config["Database__Username"]
            ?? config["Database:User"]
            ?? config["Database__User"]
            ?? config["DB_USER"]
            ?? config["POSTGRES_USER"]
            ?? config["username"]
            ?? config["USERNAME"]
            ?? config["user"]
            ?? config["USER"];

        var pass = config["Database:Password"]
            ?? config["Database__Password"]
            ?? config["DB_PASSWORD"]
            ?? config["POSTGRES_PASSWORD"]
            ?? config["password"]
            ?? config["PASSWORD"]
            ?? config["postgres-password"]
            ?? config["db-password"];

        if (string.IsNullOrWhiteSpace(pass) && !string.IsNullOrWhiteSpace(uri))
        {
            try
            {
                var uriBuilder = new Npgsql.NpgsqlConnectionStringBuilder(uri);
                if (!string.IsNullOrWhiteSpace(uriBuilder.Password))
                {
                    pass = uriBuilder.Password;
                }
            }
            catch { }
        }

        if (!string.IsNullOrWhiteSpace(uri) && string.IsNullOrWhiteSpace(explicitHost))
        {
            connectionString = uri;
        }
        else if (!string.IsNullOrWhiteSpace(explicitHost))
        {
            Npgsql.NpgsqlConnectionStringBuilder builder;
            try
            {
                builder = !string.IsNullOrWhiteSpace(connectionString)
                    ? new Npgsql.NpgsqlConnectionStringBuilder(connectionString)
                    : new Npgsql.NpgsqlConnectionStringBuilder();
            }
            catch
            {
                builder = new Npgsql.NpgsqlConnectionStringBuilder();
            }

            builder.Host = explicitHost;
            if (!string.IsNullOrWhiteSpace(explicitPort) && int.TryParse(explicitPort, out var p))
            {
                builder.Port = p;
            }
            else if (builder.Port <= 0)
            {
                builder.Port = 5432;
            }

            if (!string.IsNullOrWhiteSpace(explicitDb))
            {
                builder.Database = explicitDb;
            }
            else if (string.IsNullOrWhiteSpace(builder.Database))
            {
                builder.Database = "controlplane";
            }

            if (!string.IsNullOrWhiteSpace(explicitUser))
            {
                builder.Username = explicitUser;
            }
            else if (string.IsNullOrWhiteSpace(builder.Username))
            {
                builder.Username = "controlplane";
            }

            if (!string.IsNullOrWhiteSpace(pass))
            {
                builder.Password = pass;
            }

            connectionString = builder.ConnectionString;
        }
        else
        {
            var host = "controlplane-postgres";
            var port = "5432";
            var db = "controlplane";
            var user = "controlplane";

            if (string.IsNullOrWhiteSpace(connectionString) || connectionString.Contains("Password=;") || connectionString.EndsWith("Password="))
            {
                if (!string.IsNullOrWhiteSpace(pass))
                {
                    connectionString = $"Host={host};Port={port};Database={db};Username={user};Password={pass}";
                }
            }
            else if (!string.IsNullOrWhiteSpace(pass))
            {
                try
                {
                    var builder = new Npgsql.NpgsqlConnectionStringBuilder(connectionString);
                    if (string.IsNullOrWhiteSpace(builder.Password))
                    {
                        builder.Password = pass;
                    }
                    connectionString = builder.ConnectionString;
                }
                catch
                {
                }
            }
        }

        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException("Connection string 'ControlPlaneDatabase' or 'PostgresDatabase' not found. Ensure Aspire has referenced the database resource or provide ConnectionStrings:ControlPlaneDatabase.");
        }

        try
        {
            var builder = new Npgsql.NpgsqlConnectionStringBuilder(connectionString);
            if (builder.KeepAlive == 0) builder.KeepAlive = 15;
            if (builder.Timeout < 30) builder.Timeout = 30;
            if (builder.CommandTimeout < 60) builder.CommandTimeout = 60;
            connectionString = builder.ConnectionString;
        }
        catch
        {
        }

        return connectionString;
    }

    internal class PostgresAgentMessageBusHostedService : IHostedService
    {
        private readonly IAgentMessageBus _bus;

        public PostgresAgentMessageBusHostedService(IAgentMessageBus bus)
        {
            _bus = bus;
        }

        public Task StartAsync(CancellationToken cancellationToken) =>
            (_bus as IHostedService)?.StartAsync(cancellationToken) ?? Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) =>
            (_bus as IHostedService)?.StopAsync(cancellationToken) ?? Task.CompletedTask;
    }

    public static async Task InitializeDatabaseAsync(this IApplicationBuilder app, CancellationToken cancellationToken = default)
    {
        using var scope = app.ApplicationServices.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var logger = scope.ServiceProvider.GetRequiredService<ILogger<ControlPlaneDbContext>>();

        if (context.Database.IsSqlite())
        {
            logger.LogInformation("Standby mode active: initializing SQLite database.");
            await context.Database.EnsureCreatedAsync(cancellationToken);
            await context.Database.ExecuteSqlRawAsync(
                "CREATE TABLE IF NOT EXISTS system_settings (key TEXT NOT NULL PRIMARY KEY, value_json TEXT NOT NULL, updated_at TEXT NOT NULL);",
                cancellationToken);
            await context.Database.ExecuteSqlRawAsync(
                "CREATE TABLE IF NOT EXISTS api_tokens (id TEXT NOT NULL PRIMARY KEY, name TEXT NOT NULL, token_hash TEXT NOT NULL, token_prefix TEXT NOT NULL, role TEXT NOT NULL, created_at TEXT NOT NULL, expires_at TEXT, last_used_at TEXT, is_revoked INTEGER NOT NULL);",
                cancellationToken);
            await context.Database.ExecuteSqlRawAsync(
                @"CREATE TABLE IF NOT EXISTS push_subscriptions (
                    id TEXT NOT NULL PRIMARY KEY,
                    user_id TEXT NOT NULL,
                    user_name TEXT NOT NULL,
                    device_label TEXT NOT NULL,
                    endpoint TEXT NOT NULL,
                    p256dh TEXT NOT NULL,
                    auth_encrypted TEXT NOT NULL,
                    notify_workflow_approval INTEGER NOT NULL DEFAULT 1,
                    notify_workflow_failed INTEGER NOT NULL DEFAULT 1,
                    notify_host_offline INTEGER NOT NULL DEFAULT 1,
                    notify_workflow_completed INTEGER NOT NULL DEFAULT 0,
                    created_at TEXT NOT NULL,
                    last_used_at TEXT,
                    failure_count INTEGER NOT NULL DEFAULT 0
                );",
                cancellationToken);
            await context.Database.ExecuteSqlRawAsync(
                "CREATE UNIQUE INDEX IF NOT EXISTS ix_push_subscriptions_endpoint ON push_subscriptions (endpoint);",
                cancellationToken);
            await context.Database.ExecuteSqlRawAsync(
                "CREATE INDEX IF NOT EXISTS ix_push_subscriptions_user_id ON push_subscriptions (user_id);",
                cancellationToken);
            await context.Database.ExecuteSqlRawAsync(
                @"CREATE TABLE IF NOT EXISTS security_scan_runs (
                    id TEXT NOT NULL PRIMARY KEY,
                    started_at TEXT NOT NULL,
                    completed_at TEXT,
                    status TEXT NOT NULL,
                    triggered_by TEXT NOT NULL,
                    scope TEXT NOT NULL,
                    hosts_scanned INTEGER NOT NULL DEFAULT 0,
                    workloads_scanned INTEGER NOT NULL DEFAULT 0,
                    appliances_scanned INTEGER NOT NULL DEFAULT 0,
                    findings_new INTEGER NOT NULL DEFAULT 0,
                    findings_total INTEGER NOT NULL DEFAULT 0,
                    duration_seconds REAL,
                    error TEXT
                );",
                cancellationToken);
            await context.Database.ExecuteSqlRawAsync(
                "CREATE INDEX IF NOT EXISTS ix_security_scan_runs_started_at ON security_scan_runs (started_at);",
                cancellationToken);
            await context.Database.ExecuteSqlRawAsync(
                @"CREATE TABLE IF NOT EXISTS security_findings (
                    id TEXT NOT NULL PRIMARY KEY,
                    scan_run_id TEXT,
                    asset_type TEXT NOT NULL,
                    asset_id TEXT NOT NULL,
                    asset_name TEXT NOT NULL,
                    severity TEXT NOT NULL,
                    cvss_score REAL,
                    cve_id TEXT,
                    advisory_id TEXT,
                    title TEXT NOT NULL,
                    package_name TEXT NOT NULL,
                    installed_version TEXT,
                    fixed_version TEXT,
                    fix_available INTEGER NOT NULL DEFAULT 0,
                    status TEXT NOT NULL,
                    source TEXT NOT NULL,
                    fingerprint TEXT NOT NULL,
                    is_new INTEGER NOT NULL DEFAULT 0,
                    first_detected_at TEXT NOT NULL,
                    last_seen_at TEXT NOT NULL,
                    resolved_at TEXT,
                    metadata_json TEXT
                );",
                cancellationToken);
            await context.Database.ExecuteSqlRawAsync(
                "CREATE INDEX IF NOT EXISTS ix_security_findings_fingerprint ON security_findings (fingerprint);",
                cancellationToken);
            await context.Database.ExecuteSqlRawAsync(
                "CREATE INDEX IF NOT EXISTS ix_security_findings_asset_type_asset_id ON security_findings (asset_type, asset_id);",
                cancellationToken);
            await context.Database.ExecuteSqlRawAsync(
                "CREATE INDEX IF NOT EXISTS ix_security_findings_severity ON security_findings (severity);",
                cancellationToken);
            await context.Database.ExecuteSqlRawAsync(
                "CREATE INDEX IF NOT EXISTS ix_security_findings_status ON security_findings (status);",
                cancellationToken);
            foreach (var alter in new[]
            {
                "ALTER TABLE hosts ADD COLUMN security_packages_count INTEGER NOT NULL DEFAULT 0;",
                "ALTER TABLE hosts ADD COLUMN os_distro TEXT;",
                "ALTER TABLE hosts ADD COLUMN os_version TEXT;",
                "ALTER TABLE hosts ADD COLUMN os_codename TEXT;",
                "ALTER TABLE hosts ADD COLUMN security_packages_json TEXT;",
                "ALTER TABLE hosts ADD COLUMN agent_last_security_scan_at TEXT;",
                "ALTER TABLE push_subscriptions ADD COLUMN notify_security_alerts INTEGER NOT NULL DEFAULT 1;"
            })
            {
                try
                {
                    await context.Database.ExecuteSqlRawAsync(alter, cancellationToken);
                }
                catch
                {
                    // Ignored if column already exists
                }
            }
            try
            {
                await context.Database.ExecuteSqlRawAsync("ALTER TABLE hosts ADD COLUMN proxmox_instance_id TEXT;", cancellationToken);
            }
            catch
            {
                // Ignored if column already exists
            }
            try
            {
                await context.Database.ExecuteSqlRawAsync("ALTER TABLE hosts ADD COLUMN k8s_cluster_id TEXT;", cancellationToken);
            }
            catch
            {
                // Ignored if column already exists
            }
            try
            {
                await context.Database.ExecuteSqlRawAsync("ALTER TABLE hosts ADD COLUMN k8s_node_name TEXT;", cancellationToken);
            }
            catch
            {
                // Ignored if column already exists
            }
            try
            {
                await context.Database.ExecuteSqlRawAsync("ALTER TABLE hosts ADD COLUMN windows_license TEXT;", cancellationToken);
            }
            catch
            {
                // Ignored if column already exists
            }
            await DbSeeder.SeedStandbyAsync(context, cancellationToken);
            logger.LogInformation("SQLite database schema ensured and seeded.");
        }
        else
        {
            var dbConn = context.Database.GetDbConnection();
            logger.LogInformation("Cluster mode active: connecting to PostgreSQL '{DataSource}/{Database}', ensuring 'controlplane' schema and applying migrations.",
                dbConn.DataSource, dbConn.Database);
            await context.Database.ExecuteSqlRawAsync("CREATE SCHEMA IF NOT EXISTS controlplane;", cancellationToken);
            await context.Database.MigrateAsync(cancellationToken);
            logger.LogInformation("PostgreSQL migrations applied successfully.");
        }
    }
}
