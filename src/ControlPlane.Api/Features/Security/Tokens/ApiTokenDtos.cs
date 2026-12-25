namespace ControlPlane.Api.Features.Security.Tokens;

public record CreateApiTokenRequest(
    string Name,
    string Role = "Admin",
    int? ExpiresInDays = null
);

public record UpdateApiTokenRequest(string Role);

public record ApiTokenCreatedDto(
    Guid Id,
    string Name,
    string Token,
    string TokenPrefix,
    string Role,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt
);

public enum UpdateTokenRoleKind
{
    Updated,
    InvalidRole,
    NotFound,
    Revoked
}

public record UpdateTokenRoleResult(UpdateTokenRoleKind Kind, ApiTokenSummaryDto? Token = null)
{
    public static UpdateTokenRoleResult Updated(ApiTokenSummaryDto token) => new(UpdateTokenRoleKind.Updated, token);
    public static UpdateTokenRoleResult InvalidRole() => new(UpdateTokenRoleKind.InvalidRole);
    public static UpdateTokenRoleResult NotFound() => new(UpdateTokenRoleKind.NotFound);
    public static UpdateTokenRoleResult Revoked() => new(UpdateTokenRoleKind.Revoked);
}

public record ApiTokenSummaryDto(
    Guid Id,
    string Name,
    string TokenPrefix,
    string Role,
    DateTimeOffset CreatedAt,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? LastUsedAt,
    bool IsRevoked,
    bool IsExpired
);
