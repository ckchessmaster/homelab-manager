namespace ControlPlane.Api.Features.Orchestration.Temporal.Auth;

/// <summary>
/// Safe, non-secret metadata describing where Temporal OAuth2 configuration values were resolved from.
/// </summary>
public sealed record TemporalAuthConfigDiagnostics(
    string? TokenUrlSourceKey,
    bool TokenUrlUsedFallback,
    string? ClientIdSourceKey,
    bool ClientIdUsedFallback,
    string? ClientSecretSourceKey,
    bool ClientSecretUsedFallback,
    bool ClientSecretPresent);
