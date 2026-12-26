using ControlPlane.Api.Storage;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;

namespace ControlPlane.Api.Tests.Infrastructure;

/// <summary>
/// Lazily manages a single PostgreSQL container (or TEST_POSTGRES_CONNECTION_STRING)
/// shared across the entire test run, provisioning isolated databases per test scope.
/// </summary>
public static class SharedTestPostgres
{
    private static readonly SemaphoreSlim InitLock = new(1, 1);
    private static PostgreSqlContainer? _container;
    private static string? _adminConnectionString;
    private static int _maxConnections = 100;

    private static string EnsureAdminConnectionString()
    {
        if (!string.IsNullOrWhiteSpace(_adminConnectionString))
        {
            return _adminConnectionString;
        }

        InitLock.Wait();
        try
        {
            if (!string.IsNullOrWhiteSpace(_adminConnectionString))
            {
                return _adminConnectionString;
            }

            string rawConnStr;
            var external = Environment.GetEnvironmentVariable("TEST_POSTGRES_CONNECTION_STRING");
            if (!string.IsNullOrWhiteSpace(external))
            {
                rawConnStr = external;
            }
            else
            {
                _container = new PostgreSqlBuilder("postgres:16-alpine")
                    .WithDatabase("controlplane_tests")
                    .WithUsername("controlplane")
                    .WithPassword("controlplane_test_pw")
                    .Build();

                _container.StartAsync().GetAwaiter().GetResult();
                rawConnStr = _container.GetConnectionString();
            }

            _adminConnectionString = new NpgsqlConnectionStringBuilder(rawConnStr)
            {
                Pooling = false,
                Timeout = 30,
                CommandTimeout = 30
            }.ConnectionString;

            try
            {
                using var conn = new NpgsqlConnection(_adminConnectionString);
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SHOW max_connections;";
                if (int.TryParse(cmd.ExecuteScalar()?.ToString(), out var parsed) && parsed > 0)
                {
                    _maxConnections = parsed;
                }
            }
            catch
            {
                _maxConnections = 100;
            }

            return _adminConnectionString;
        }
        finally
        {
            InitLock.Release();
        }
    }

    public static TestPostgresDatabase CreateDatabase()
    {
        var adminConnStr = EnsureAdminConnectionString();
        var dbName = $"cp_test_{Guid.NewGuid():N}";

        InitLock.Wait();
        try
        {
            using var adminConn = new NpgsqlConnection(adminConnStr);
            adminConn.Open();

            // Reclaim stale idle non-LISTEN connections only when approaching the server's
            // max_connections limit (e.g., stock local containers at max_connections=100).
            var reclaimThreshold = Math.Max(65, (int)(_maxConnections * 0.8));
            using (var checkCmd = adminConn.CreateCommand())
            {
                checkCmd.CommandText = "SELECT count(*) FROM pg_stat_activity WHERE datname LIKE 'cp_test_%';";
                var openCount = Convert.ToInt64(checkCmd.ExecuteScalar() ?? 0L);
                if (openCount >= reclaimThreshold)
                {
                    using var reclaimCmd = adminConn.CreateCommand();
                    reclaimCmd.CommandText = """
                        SELECT pg_terminate_backend(pid)
                        FROM pg_stat_activity
                        WHERE datname LIKE 'cp_test_%'
                          AND state = 'idle'
                          AND state_change < now() - interval '3 seconds'
                          AND (query IS NULL OR query NOT ILIKE 'LISTEN %')
                          AND pid <> pg_backend_pid();
                        """;
                    reclaimCmd.ExecuteNonQuery();
                }
            }

            using var cmd = adminConn.CreateCommand();
            cmd.CommandText = $"CREATE DATABASE \"{dbName}\";";
            cmd.ExecuteNonQuery();
        }
        finally
        {
            InitLock.Release();
        }

        // One-shot unpooled connection for schema creation and migrations so zero idle
        // connections are retained across hundreds of isolated test databases.
        var migrationConnStr = new NpgsqlConnectionStringBuilder(adminConnStr)
        {
            Database = dbName,
            Pooling = false,
            Timeout = 30,
            CommandTimeout = 30
        }.ConnectionString;

        var testConnStr = new NpgsqlConnectionStringBuilder(adminConnStr)
        {
            Database = dbName,
            Pooling = true,
            MinPoolSize = 0,
            MaxPoolSize = _maxConnections >= 200 ? 8 : 5,
            ConnectionIdleLifetime = 2,
            ConnectionPruningInterval = 1,
            Timeout = 30,
            CommandTimeout = 30
        }.ConnectionString;

        // Pre-apply schema and migrations so tests calling EnsureCreated() before
        // WebApplicationFactory boots MigrateAsync() never hit 42P07 relation already exists.
        var opts = new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseNpgsql(migrationConnStr, npgsql =>
            {
                npgsql.EnableRetryOnFailure(5, TimeSpan.FromSeconds(5), null);
            })
            .UseSnakeCaseNamingConvention()
            .Options;

        using (var ctx = new ControlPlaneDbContext(opts))
        {
            ctx.Database.ExecuteSqlRaw("CREATE SCHEMA IF NOT EXISTS controlplane;");
            ctx.Database.Migrate();
        }

        return new TestPostgresDatabase(adminConnStr, testConnStr, dbName);
    }

    public static void ConfigureDbContext(DbContextOptionsBuilder options, TestPostgresDatabase database)
    {
        options.UseNpgsql(database.ConnectionString, npgsql =>
        {
            npgsql.EnableRetryOnFailure(5, TimeSpan.FromSeconds(5), null);
        }).UseSnakeCaseNamingConvention();
    }

    public sealed class TestPostgresDatabase : IDisposable, IAsyncDisposable
    {
        private readonly string _adminConnectionString;
        private readonly string _databaseName;
        private int _disposed;

        public string ConnectionString { get; }

        public TestPostgresDatabase(string adminConnectionString, string connectionString, string databaseName)
        {
            _adminConnectionString = adminConnectionString;
            ConnectionString = connectionString;
            _databaseName = databaseName;
        }

        public void Open() { }

        public Task OpenAsync(CancellationToken ct = default) => Task.CompletedTask;

        public void Close() { }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try
            {
                using var adminConn = new NpgsqlConnection(_adminConnectionString);
                adminConn.Open();
                using var cmd = adminConn.CreateCommand();
                cmd.CommandText = $"DROP DATABASE IF EXISTS \"{_databaseName}\" WITH (FORCE);";
                cmd.ExecuteNonQuery();
            }
            catch
            {
                // Best effort cleanup at test teardown
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
