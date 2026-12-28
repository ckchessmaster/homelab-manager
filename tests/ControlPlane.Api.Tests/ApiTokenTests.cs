using ControlPlane.Api.Tests.Infrastructure;
using System.Security.Claims;
using ControlPlane.Api.Features.Security.Tokens;
using ControlPlane.Api.Security;
using ControlPlane.Api.Storage;
using EFCore.NamingConventions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ControlPlane.Api.Tests;

public class ApiTokenTests
{
    private (ControlPlaneDbContext Db, ApiTokenService Service, string TempDb) CreateService()
    {
        var tempDb = Path.Combine(Path.GetTempPath(), $"cp-test-tokens-{Guid.NewGuid():N}.db");
        var services = new ServiceCollection();
        var pgConn_1 = SharedTestPostgres.CreateDatabase().ConnectionString;
        services.AddDbContext<ControlPlaneDbContext>(opt => opt.UseNpgsql(pgConn_1).UseSnakeCaseNamingConvention());
        services.AddLogging();
        services.AddScoped<ApiTokenService>();

        var sp = services.BuildServiceProvider();
        var scope = sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        db.Database.EnsureCreated();

        var logger = NullLogger<ApiTokenService>.Instance;
        var service = new ApiTokenService(db, logger);

        return (db, service, tempDb);
    }

    [Fact]
    public async Task CreateTokenAsync_GeneratesSecureToken_AndHashesInDb()
    {
        var (db, service, tempDb) = CreateService();
        try
        {
            var req = new CreateApiTokenRequest("Test MCP Token", "Operator", 30);
            var created = await service.CreateTokenAsync(req);

            Assert.NotNull(created);
            Assert.Equal("Test MCP Token", created.Name);
            Assert.Equal("Operator", created.Role);
            Assert.StartsWith("cp_pat_", created.Token);
            Assert.StartsWith("cp_pat_", created.TokenPrefix);
            Assert.NotNull(created.ExpiresAt);

            // Verify DB entity
            var entity = await db.ApiTokens.FindAsync(created.Id);
            Assert.NotNull(entity);
            Assert.Equal(ApiTokenService.HashToken(created.Token), entity.TokenHash);
            Assert.False(entity.IsRevoked);
        }
        finally
        {
            try { File.Delete(tempDb); } catch { }
        }
    }

    [Fact]
    public async Task ValidateTokenAsync_ValidToken_ReturnsEntityAndUpdatesLastUsed()
    {
        var (db, service, tempDb) = CreateService();
        try
        {
            var req = new CreateApiTokenRequest("Agent Runner", "Admin");
            var created = await service.CreateTokenAsync(req);

            var validated = await service.ValidateTokenAsync(created.Token);
            Assert.NotNull(validated);
            Assert.Equal(created.Id, validated.Id);
            Assert.NotNull(validated.LastUsedAt);
        }
        finally
        {
            try { File.Delete(tempDb); } catch { }
        }
    }

    [Fact]
    public async Task ValidateTokenAsync_RevokedToken_ReturnsNull()
    {
        var (db, service, tempDb) = CreateService();
        try
        {
            var req = new CreateApiTokenRequest("Revoked App", "Viewer");
            var created = await service.CreateTokenAsync(req);

            var revoked = await service.RevokeTokenAsync(created.Id);
            Assert.True(revoked);

            var validated = await service.ValidateTokenAsync(created.Token);
            Assert.Null(validated);
        }
        finally
        {
            try { File.Delete(tempDb); } catch { }
        }
    }

    [Fact]
    public async Task ValidateTokenAsync_ExpiredToken_ReturnsNull()
    {
        var (db, service, tempDb) = CreateService();
        try
        {
            var req = new CreateApiTokenRequest("Expired App", "Admin", 0);
            var created = await service.CreateTokenAsync(req);

            // Manually expire in DB
            var entity = await db.ApiTokens.FindAsync(created.Id);
            Assert.NotNull(entity);
            entity.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-5);
            await db.SaveChangesAsync();

            var validated = await service.ValidateTokenAsync(created.Token);
            Assert.Null(validated);
        }
        finally
        {
            try { File.Delete(tempDb); } catch { }
        }
    }

    [Fact]
    public async Task UpdateTokenRoleAsync_ValidRole_UpdatesRoleAndNormalizesCasing()
    {
        var (db, service, tempDb) = CreateService();
        try
        {
            var created = await service.CreateTokenAsync(new CreateApiTokenRequest("Editable Token", "Admin"));

            var result = await service.UpdateTokenRoleAsync(created.Id, " operator ");

            Assert.Equal(UpdateTokenRoleKind.Updated, result.Kind);
            Assert.NotNull(result.Token);
            Assert.Equal("Operator", result.Token.Role);

            var entity = await db.ApiTokens.FindAsync(created.Id);
            Assert.NotNull(entity);
            Assert.Equal("Operator", entity.Role);
        }
        finally
        {
            try { File.Delete(tempDb); } catch { }
        }
    }

    [Fact]
    public async Task UpdateTokenRoleAsync_InvalidRole_ReturnsInvalidRoleWithoutModifyingDb()
    {
        var (db, service, tempDb) = CreateService();
        try
        {
            var created = await service.CreateTokenAsync(new CreateApiTokenRequest("Strict Token", "Viewer"));

            var result = await service.UpdateTokenRoleAsync(created.Id, "Superuser");

            Assert.Equal(UpdateTokenRoleKind.InvalidRole, result.Kind);
            Assert.Null(result.Token);

            var entity = await db.ApiTokens.FindAsync(created.Id);
            Assert.NotNull(entity);
            Assert.Equal("Viewer", entity.Role);
        }
        finally
        {
            try { File.Delete(tempDb); } catch { }
        }
    }

    [Fact]
    public async Task UpdateTokenRoleAsync_MissingToken_ReturnsNotFound()
    {
        var (_, service, tempDb) = CreateService();
        try
        {
            var result = await service.UpdateTokenRoleAsync(Guid.NewGuid(), "Admin");
            Assert.Equal(UpdateTokenRoleKind.NotFound, result.Kind);
            Assert.Null(result.Token);
        }
        finally
        {
            try { File.Delete(tempDb); } catch { }
        }
    }

    [Fact]
    public async Task UpdateTokenRoleAsync_RevokedToken_ReturnsRevoked()
    {
        var (db, service, tempDb) = CreateService();
        try
        {
            var created = await service.CreateTokenAsync(new CreateApiTokenRequest("Gone Token", "Operator"));
            var revoked = await service.RevokeTokenAsync(created.Id);
            Assert.True(revoked);

            var result = await service.UpdateTokenRoleAsync(created.Id, "Admin");

            Assert.Equal(UpdateTokenRoleKind.Revoked, result.Kind);
            Assert.Null(result.Token);

            var entity = await db.ApiTokens.FindAsync(created.Id);
            Assert.NotNull(entity);
            Assert.Equal("Operator", entity.Role);
        }
        finally
        {
            try { File.Delete(tempDb); } catch { }
        }
    }

    [Fact]
    public async Task UpdateTokenRoleAsync_UpdatedRoleReflectedOnNextValidation()
    {
        var (_, service, tempDb) = CreateService();
        try
        {
            var created = await service.CreateTokenAsync(new CreateApiTokenRequest("Role Flow Token", "Viewer"));

            var update = await service.UpdateTokenRoleAsync(created.Id, "admin");
            Assert.Equal(UpdateTokenRoleKind.Updated, update.Kind);
            Assert.Equal("Admin", update.Token!.Role);

            var validated = await service.ValidateTokenAsync(created.Token);
            Assert.NotNull(validated);
            Assert.Equal("Admin", validated.Role);
        }
        finally
        {
            try { File.Delete(tempDb); } catch { }
        }
    }

    [Fact]
    public async Task ListTokensAsync_ReturnsSummaryWithExpirationState()
    {
        var (db, service, tempDb) = CreateService();
        try
        {
            await service.CreateTokenAsync(new CreateApiTokenRequest("Token A", "Admin"));
            await service.CreateTokenAsync(new CreateApiTokenRequest("Token B", "Viewer", 7));

            var list = await service.ListTokensAsync();
            Assert.Equal(2, list.Count);
            Assert.Contains(list, t => t.Name == "Token A");
            Assert.Contains(list, t => t.Name == "Token B");
        }
        finally
        {
            try { File.Delete(tempDb); } catch { }
        }
    }

    private sealed class MutableTimeProvider(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    [Fact]
    public async Task ValidateTokenAsync_ThrottlesLastUsedAtWritesToOneMinute()
    {
        var services = new ServiceCollection();
        var pgConn = SharedTestPostgres.CreateDatabase().ConnectionString;
        services.AddDbContext<ControlPlaneDbContext>(opt => opt.UseNpgsql(pgConn).UseSnakeCaseNamingConvention());
        using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        await db.Database.EnsureCreatedAsync();

        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 28, 1, 0, 0, TimeSpan.Zero));
        var service = new ApiTokenService(db, NullLogger<ApiTokenService>.Instance, clock);

        var created = await service.CreateTokenAsync(new CreateApiTokenRequest("Throttled Token", "Viewer"));

        var first = await service.ValidateTokenAsync(created.Token);
        Assert.NotNull(first);
        var firstSeen = first.LastUsedAt;
        Assert.Equal(clock.GetUtcNow(), firstSeen);

        // 30s later: LastUsedAt should NOT be updated
        clock.Advance(TimeSpan.FromSeconds(30));
        var second = await service.ValidateTokenAsync(created.Token);
        Assert.NotNull(second);
        Assert.Equal(firstSeen, second.LastUsedAt);

        // 31s later (61s total): LastUsedAt SHOULD be updated
        clock.Advance(TimeSpan.FromSeconds(31));
        var third = await service.ValidateTokenAsync(created.Token);
        Assert.NotNull(third);
        Assert.Equal(clock.GetUtcNow(), third.LastUsedAt);
    }
}
