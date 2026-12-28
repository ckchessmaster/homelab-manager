using System.Security.Cryptography;
using System.Text;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using Microsoft.EntityFrameworkCore;

namespace ControlPlane.Api.Features.Security.Tokens;

public class ApiTokenService
{
    private static readonly TimeSpan LastUsedAtUpdateInterval = TimeSpan.FromMinutes(1);

    private readonly ControlPlaneDbContext _db;
    private readonly ILogger<ApiTokenService> _logger;
    private readonly TimeProvider _timeProvider;

    public ApiTokenService(ControlPlaneDbContext db, ILogger<ApiTokenService> logger, TimeProvider? timeProvider = null)
    {
        _db = db;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<ApiTokenCreatedDto> CreateTokenAsync(CreateApiTokenRequest request, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(request.Name))
        {
            throw new ArgumentException("Token name is required.", nameof(request));
        }

        // Backward compatible: invalid or missing roles fall back to Admin on creation.
        var normalizedRole = TryNormalizeRole(request.Role, out var canonicalRole)
            ? canonicalRole
            : "Admin";

        var randomBytes = RandomNumberGenerator.GetBytes(32);
        var hexToken = Convert.ToHexString(randomBytes).ToLowerInvariant();
        var rawToken = $"cp_pat_{hexToken}";
        var tokenPrefix = $"cp_pat_{hexToken.Substring(0, 8)}...";
        var tokenHash = HashToken(rawToken);

        DateTimeOffset? expiresAt = request.ExpiresInDays.HasValue && request.ExpiresInDays.Value > 0
            ? DateTimeOffset.UtcNow.AddDays(request.ExpiresInDays.Value)
            : null;

        var entity = new ApiToken
        {
            Id = Guid.NewGuid(),
            Name = request.Name.Trim(),
            TokenHash = tokenHash,
            TokenPrefix = tokenPrefix,
            Role = normalizedRole,
            CreatedAt = DateTimeOffset.UtcNow,
            ExpiresAt = expiresAt,
            IsRevoked = false
        };

        _db.ApiTokens.Add(entity);
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation("Created new Personal Access Token '{Name}' (Role: {Role}, Prefix: {Prefix})",
            entity.Name, entity.Role, entity.TokenPrefix);

        return new ApiTokenCreatedDto(
            entity.Id,
            entity.Name,
            rawToken,
            entity.TokenPrefix,
            entity.Role,
            entity.CreatedAt,
            entity.ExpiresAt
        );
    }

    /// <summary>
    /// Normalizes a role string to its canonical casing ("Admin" | "Operator" | "Viewer").
    /// Returns false when the role is empty or not one of the three supported roles.
    /// </summary>
    public static bool TryNormalizeRole(string? role, out string normalizedRole)
    {
        normalizedRole = string.Empty;
        if (string.IsNullOrWhiteSpace(role))
        {
            return false;
        }

        var trimmed = role.Trim();
        if (trimmed.Equals("Admin", StringComparison.OrdinalIgnoreCase))
        {
            normalizedRole = "Admin";
            return true;
        }

        if (trimmed.Equals("Operator", StringComparison.OrdinalIgnoreCase))
        {
            normalizedRole = "Operator";
            return true;
        }

        if (trimmed.Equals("Viewer", StringComparison.OrdinalIgnoreCase))
        {
            normalizedRole = "Viewer";
            return true;
        }

        return false;
    }

    /// <summary>
    /// Updates the permission role on an existing (non-revoked) Personal Access Token.
    /// </summary>
    public async Task<UpdateTokenRoleResult> UpdateTokenRoleAsync(Guid id, string role, CancellationToken ct = default)
    {
        if (!TryNormalizeRole(role, out var normalizedRole))
        {
            _logger.LogWarning("Rejected role update for token {Id}: role '{Role}' is not Admin, Operator, or Viewer.", id, role);
            return UpdateTokenRoleResult.InvalidRole();
        }

        var token = await _db.ApiTokens.FindAsync(new object[] { id }, ct);
        if (token == null)
        {
            return UpdateTokenRoleResult.NotFound();
        }

        if (token.IsRevoked)
        {
            _logger.LogWarning("Rejected role update for revoked token '{Name}' ({Id}).", token.Name, token.Id);
            return UpdateTokenRoleResult.Revoked();
        }

        var previousRole = token.Role;
        if (previousRole != normalizedRole)
        {
            token.Role = normalizedRole;
            await _db.SaveChangesAsync(ct);

            _logger.LogInformation("Updated Personal Access Token '{Name}' ({Id}) role: {PreviousRole} -> {NewRole}",
                token.Name, token.Id, previousRole, normalizedRole);
        }

        var now = DateTimeOffset.UtcNow;
        return UpdateTokenRoleResult.Updated(new ApiTokenSummaryDto(
            token.Id,
            token.Name,
            token.TokenPrefix,
            token.Role,
            token.CreatedAt,
            token.ExpiresAt,
            token.LastUsedAt,
            token.IsRevoked,
            token.ExpiresAt.HasValue && token.ExpiresAt.Value < now
        ));
    }

    public async Task<List<ApiTokenSummaryDto>> ListTokensAsync(CancellationToken ct = default)
    {
        var tokens = await _db.ApiTokens
            .AsNoTracking()
            .ToListAsync(ct);

        var now = DateTimeOffset.UtcNow;
        return tokens
            .OrderByDescending(t => t.CreatedAt)
            .Select(t => new ApiTokenSummaryDto(
                t.Id,
                t.Name,
                t.TokenPrefix,
                t.Role,
                t.CreatedAt,
                t.ExpiresAt,
                t.LastUsedAt,
                t.IsRevoked,
                t.ExpiresAt.HasValue && t.ExpiresAt.Value < now
            )).ToList();
    }

    public async Task<bool> RevokeTokenAsync(Guid id, CancellationToken ct = default)
    {
        var token = await _db.ApiTokens.FindAsync(new object[] { id }, ct);
        if (token == null)
        {
            return false;
        }

        token.IsRevoked = true;
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation("Revoked Personal Access Token '{Name}' ({Id})", token.Name, token.Id);
        return true;
    }

    public async Task<bool> DeleteTokenAsync(Guid id, CancellationToken ct = default)
    {
        var token = await _db.ApiTokens.FindAsync(new object[] { id }, ct);
        if (token == null)
        {
            return false;
        }

        _db.ApiTokens.Remove(token);
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation("Deleted Personal Access Token '{Name}' ({Id})", token.Name, token.Id);
        return true;
    }

    public async Task<ApiToken?> ValidateTokenAsync(string rawToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return null;
        }

        var hash = HashToken(rawToken.Trim());
        var token = await _db.ApiTokens.FirstOrDefaultAsync(t => t.TokenHash == hash && !t.IsRevoked, ct);

        if (token == null)
        {
            return null;
        }

        var now = _timeProvider.GetUtcNow();
        if (token.ExpiresAt.HasValue && token.ExpiresAt.Value < now)
        {
            _logger.LogWarning("Personal Access Token '{Name}' has expired.", token.Name);
            return null;
        }

        // Throttle LastUsedAt DB writes to at most once per minute per token
        if (!token.LastUsedAt.HasValue || (now - token.LastUsedAt.Value) >= LastUsedAtUpdateInterval)
        {
            token.LastUsedAt = now;
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to update LastUsedAt for token '{Name}'.", token.Name);
            }
        }

        return token;
    }

    public static string HashToken(string token)
    {
        using var sha256 = SHA256.Create();
        var bytes = sha256.ComputeHash(Encoding.UTF8.GetBytes(token));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
