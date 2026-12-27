using System.Text.Json;
using ControlPlane.Api.Security;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ControlPlane.Api.Features.Orchestration;

/// <summary>
/// Persisted global orchestration engine settings (SystemSettings key 'orchestration_settings').
/// Applies to both standalone and rolling Temporal upgrade workflows across all OS families.
/// </summary>
public class OrchestrationSettings
{
    public const string SettingKey = "orchestration_settings";

    /// <summary>
    /// Default package upgrade deadline. Raised from the historical hardcoded 35 minutes after
    /// Windows Server 2025 cumulative updates were proven to take ~57 minutes on WIN-TITA-SERVER.
    /// </summary>
    public const int DefaultUpgradeTimeoutMinutes = 90;

    public const int MinUpgradeTimeoutMinutes = 10;

    public const int MaxUpgradeTimeoutMinutes = 360;

    /// <summary>
    /// Maximum wall-clock minutes allowed for the package upgrade phase of a host upgrade
    /// (detached polling deadline and legacy activity StartToClose timeout).
    /// </summary>
    public int UpgradeTimeoutMinutes { get; set; } = DefaultUpgradeTimeoutMinutes;
}

public record OrchestrationSettingsDto(
    int UpgradeTimeoutMinutes,
    int MinUpgradeTimeoutMinutes,
    int MaxUpgradeTimeoutMinutes
);

public record UpdateOrchestrationSettingsRequest(
    int UpgradeTimeoutMinutes
);

/// <summary>
/// Thrown when an orchestration settings update contains values outside the supported range.
/// Mapped to HTTP 400 by the settings endpoints.
/// </summary>
public class OrchestrationSettingsValidationException : Exception
{
    public OrchestrationSettingsValidationException(string message) : base(message)
    {
    }
}

public interface IOrchestrationSettingsService
{
    Task<OrchestrationSettingsDto> GetSettingsAsync(CancellationToken ct = default);
    Task<OrchestrationSettingsDto> UpdateSettingsAsync(UpdateOrchestrationSettingsRequest request, CancellationToken ct = default);
}

/// <summary>
/// Reads and updates global orchestration settings persisted in the existing SystemSettings
/// key-value table (no schema migration required; works identically on PostgreSQL and SQLite).
/// </summary>
public class OrchestrationSettingsService : IOrchestrationSettingsService
{
    private static readonly JsonSerializerOptions SettingsJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ControlPlaneDbContext _db;

    public OrchestrationSettingsService(ControlPlaneDbContext db)
    {
        _db = db;
    }

    public async Task<OrchestrationSettingsDto> GetSettingsAsync(CancellationToken ct = default)
    {
        var settings = await LoadSettingsAsync(_db, ct);
        return ToDto(settings);
    }

    public async Task<OrchestrationSettingsDto> UpdateSettingsAsync(UpdateOrchestrationSettingsRequest request, CancellationToken ct = default)
    {
        if (request.UpgradeTimeoutMinutes < OrchestrationSettings.MinUpgradeTimeoutMinutes
            || request.UpgradeTimeoutMinutes > OrchestrationSettings.MaxUpgradeTimeoutMinutes)
        {
            throw new OrchestrationSettingsValidationException(
                $"Upgrade timeout must be between {OrchestrationSettings.MinUpgradeTimeoutMinutes} and {OrchestrationSettings.MaxUpgradeTimeoutMinutes} minutes.");
        }

        var settings = new OrchestrationSettings
        {
            UpgradeTimeoutMinutes = request.UpgradeTimeoutMinutes
        };

        var entity = await _db.SystemSettings.FirstOrDefaultAsync(s => s.Key == OrchestrationSettings.SettingKey, ct);
        if (entity is null)
        {
            entity = new SystemSetting { Key = OrchestrationSettings.SettingKey };
            _db.SystemSettings.Add(entity);
        }

        entity.ValueJson = JsonSerializer.Serialize(settings, SettingsJsonOptions);
        entity.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);

        return ToDto(settings);
    }

    internal static OrchestrationSettingsDto ToDto(OrchestrationSettings settings) => new(
        UpgradeTimeoutMinutes: settings.UpgradeTimeoutMinutes,
        MinUpgradeTimeoutMinutes: OrchestrationSettings.MinUpgradeTimeoutMinutes,
        MaxUpgradeTimeoutMinutes: OrchestrationSettings.MaxUpgradeTimeoutMinutes);

    internal static async Task<OrchestrationSettings> LoadSettingsAsync(ControlPlaneDbContext db, CancellationToken ct)
    {
        var entity = await db.SystemSettings
            .AsNoTracking()
            .FirstOrDefaultAsync(s => s.Key == OrchestrationSettings.SettingKey, ct);

        if (entity is null || string.IsNullOrWhiteSpace(entity.ValueJson))
        {
            return new OrchestrationSettings();
        }

        OrchestrationSettings settings;
        try
        {
            settings = JsonSerializer.Deserialize<OrchestrationSettings>(entity.ValueJson, SettingsJsonOptions)
                       ?? new OrchestrationSettings();
        }
        catch (JsonException)
        {
            // Corrupt persisted payload: fall back to safe defaults rather than failing reads.
            settings = new OrchestrationSettings();
        }

        settings.UpgradeTimeoutMinutes = Math.Clamp(
            settings.UpgradeTimeoutMinutes,
            OrchestrationSettings.MinUpgradeTimeoutMinutes,
            OrchestrationSettings.MaxUpgradeTimeoutMinutes);

        return settings;
    }
}

public static class OrchestrationSettingsEndpoints
{
    public static IEndpointRouteBuilder MapOrchestrationSettingsEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/orchestration")
            .WithTags("Orchestration")
            .RequireAuthorization(AuthConstants.RequireViewer);

        group.MapGet("/settings", async (IOrchestrationSettingsService service, CancellationToken ct) =>
        {
            var settings = await service.GetSettingsAsync(ct);
            return Results.Ok(settings);
        });

        app.MapPut("/api/v1/orchestration/settings", async (
            [FromBody] UpdateOrchestrationSettingsRequest request,
            IOrchestrationSettingsService service,
            CancellationToken ct) =>
        {
            try
            {
                var settings = await service.UpdateSettingsAsync(request, ct);
                return Results.Ok(settings);
            }
            catch (OrchestrationSettingsValidationException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        }).RequireAuthorization(AuthConstants.RequireAdmin);

        return app;
    }
}