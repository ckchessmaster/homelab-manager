using ControlPlane.Api.Storage;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace ControlPlane.Api.Tests.Infrastructure;

/// <summary>
/// Shared Testcontainers PostgreSQL fixture for integration tests.
/// Honours TEST_POSTGRES_CONNECTION_STRING when provided so tests can run against
/// an external PostgreSQL instance without Docker.
/// </summary>
public sealed class PostgresTestFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _container;
    private string? _adminConnectionString;

    public bool IsExternalPostgres { get; private set; }

    public string ConnectionString { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        var external = Environment.GetEnvironmentVariable("TEST_POSTGRES_CONNECTION_STRING");
        if (!string.IsNullOrWhiteSpace(external))
        {
            IsExternalPostgres = true;
            _adminConnectionString = new NpgsqlConnectionStringBuilder(external)
            {
                Pooling = false,
                Timeout = 30,
                CommandTimeout = 30
            }.ConnectionString;
            ConnectionString = _adminConnectionString;
            return;
        }

        _container = new PostgreSqlBuilder("postgres:16-alpine")
            .WithDatabase("controlplane_tests")
            .WithUsername("controlplane")
            .WithPassword("controlplane_test_pw")
            .Build();

        await _container.StartAsync();
        _adminConnectionString = new NpgsqlConnectionStringBuilder(_container.GetConnectionString())
        {
            Pooling = false,
            Timeout = 30,
            CommandTimeout = 30
        }.ConnectionString;
        ConnectionString = _adminConnectionString;
    }

    public async Task DisposeAsync()
    {
        if (_container != null)
        {
            await _container.DisposeAsync();
        }
    }

    /// <summary>
    /// Creates an isolated PostgreSQL database inside the shared container/server
    /// and applies all ControlPlane EF Core migrations.
    /// </summary>
    public async Task<string> CreateIsolatedDatabaseAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_adminConnectionString))
        {
            throw new InvalidOperationException("PostgresTestFixture has not been initialized.");
        }

        var dbName = $"cp_test_{Guid.NewGuid():N}";
        await using (var adminConn = new NpgsqlConnection(_adminConnectionString))
        {
            await adminConn.OpenAsync(ct);
            await using var cmd = adminConn.CreateCommand();
            cmd.CommandText = $"CREATE DATABASE \"{dbName}\";";
            await cmd.ExecuteNonQueryAsync(ct);
        }

        var builder = new NpgsqlConnectionStringBuilder(_adminConnectionString)
        {
            Database = dbName,
            Pooling = true,
            MinPoolSize = 0,
            MaxPoolSize = 5,
            ConnectionIdleLifetime = 2,
            ConnectionPruningInterval = 1
        };

        await using var ctx = CreateDbContext(builder.ConnectionString);
        await ctx.Database.ExecuteSqlRawAsync("CREATE SCHEMA IF NOT EXISTS controlplane;", ct);
        await ctx.Database.MigrateAsync(ct);

        return builder.ConnectionString;
    }

    public async Task DropDatabaseAsync(string connectionString, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_adminConnectionString))
        {
            return;
        }

        var targetBuilder = new NpgsqlConnectionStringBuilder(connectionString);
        var dbName = targetBuilder.Database;
        if (string.IsNullOrWhiteSpace(dbName) || !dbName.StartsWith("cp_test_", StringComparison.Ordinal))
        {
            return;
        }

        await using var adminConn = new NpgsqlConnection(_adminConnectionString);
        await adminConn.OpenAsync(ct);
        await using var cmd = adminConn.CreateCommand();
        cmd.CommandText = $"DROP DATABASE IF EXISTS \"{dbName}\" WITH (FORCE);";
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public static ControlPlaneDbContext CreateDbContext(string connectionString)
    {
        var options = new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseNpgsql(connectionString, npgsql =>
            {
                npgsql.EnableRetryOnFailure(5, TimeSpan.FromSeconds(5), null);
            })
            .UseSnakeCaseNamingConvention()
            .Options;

        return new ControlPlaneDbContext(options);
    }
}

[CollectionDefinition(Name)]
public sealed class PostgresTestCollection : ICollectionFixture<PostgresTestFixture>
{
    public const string Name = "PostgresTests";
}
