namespace ControlPlane.Api.Features.Adapters.Kubernetes.Helm;

public record HelmChartUpdateInfoDto(
    string ChartName,
    string CurrentVersion,
    string? LatestVersion,
    string? CurrentAppVersion = null,
    string? LatestAppVersion = null,
    bool IsOutdated = false,
    string? UpdateType = null, // "major" | "minor" | "patch"
    string? RepoUrl = null,
    string? Message = null,
    DateTimeOffset? CheckedAt = null,
    List<string>? AvailableVersions = null,
    bool AuthRequired = false
);

/// <summary>
/// Masked, API-safe view of a release's persisted registry authentication binding.
/// Never contains secrets, tokens, or dockerconfigjson payloads.
/// </summary>
public record HelmReleaseAuthDto(
    string AuthType, // "secret" | "credentials"
    string? RegistrySecretName = null,
    string? RegistryUsername = null,
    bool HasRegistryCredentials = false
);

/// <summary>
/// Per-release registry authentication binding persisted in SystemSettings under
/// <see cref="HelmRepoStore.AuthSettingsKey"/>. Passwords are supplied as plaintext to
/// <see cref="IHelmRepoStore.SaveReleaseAuthAsync"/> and encrypted (AES-256-GCM) by the store
/// before persistence; the persisted/in-memory form carries <see cref="EncryptedPassword"/> only.
/// </summary>
public record HelmReleaseAuthBinding(
    string AuthType, // "secret" | "credentials"
    string? SecretName = null,
    string? SecretNamespace = null,
    string? Username = null,
    string? Password = null, // plaintext input for SaveReleaseAuthAsync only; never persisted
    string? EncryptedPassword = null,
    DateTimeOffset? UpdatedAt = null
);

/// <summary>
/// Resolved per-release registry credentials passed to <see cref="IHelmUpdateService"/> so update
/// checks use a release's own secret/credentials without mutating the global host-keyed
/// <see cref="IRegistryCredentialStore"/> cache. <see cref="CacheScope"/> is included in update
/// cache keys so two releases sharing a chart/repository but different credentials never share
/// each other's cached result. Never serialized to API responses.
/// </summary>
public record HelmRegistryAuthContext(
    string CacheScope,
    string? Username = null,
    string? Password = null,
    string? DockerConfigJson = null,
    string? ResolutionError = null
);

public record HelmCheckUpdatesRequestDto(
    bool Force = false,
    List<string>? ReleaseNames = null
);

public record HelmReleaseSummaryDto(
    string Name,
    string Namespace,
    int Revision,
    DateTimeOffset Updated,
    string Status,
    string Chart,
    string ChartName,
    string ChartVersion,
    string AppVersion,
    string? Description = null,
    string? Notes = null,
    HelmChartUpdateInfoDto? UpdateInfo = null,
    string? RepoUrl = null,
    HelmReleaseAuthDto? RegistryAuth = null
);

public record HelmReleaseDetailDto(
    string Name,
    string Namespace,
    int Revision,
    DateTimeOffset Updated,
    string Status,
    string Chart,
    string ChartName,
    string ChartVersion,
    string AppVersion,
    string? Description = null,
    string? Notes = null,
    string? ValuesYaml = null,
    string? Manifest = null,
    string? RepoUrl = null,
    HelmChartUpdateInfoDto? UpdateInfo = null,
    string? ComputedValuesYaml = null,
    HelmReleaseAuthDto? RegistryAuth = null
);

public record HelmReleaseRevisionDto(
    int Revision,
    DateTimeOffset Updated,
    string Status,
    string Chart,
    string AppVersion,
    string? Description = null
);

public record InstallHelmReleaseRequestDto(
    string ReleaseName,
    string Namespace,
    string ChartName,
    string? RepoUrl = null,
    string? Version = null,
    string? ValuesYaml = null,
    bool CreateNamespace = true,
    bool Wait = false,
    int TimeoutSeconds = 300,
    bool ReuseValues = false,
    bool ResetValues = false,
    string? RegistryUsername = null,
    string? RegistryPassword = null,
    string? RegistrySecretName = null,
    string? RegistryConfigJson = null,
    bool ClearRegistryAuth = false
);

public record UpgradeHelmReleaseRequestDto(
    string? ChartName = null,
    string? RepoUrl = null,
    string? Version = null,
    string? ValuesYaml = null,
    bool ReuseValues = false,
    bool ResetValues = false,
    bool Wait = false,
    int TimeoutSeconds = 300,
    string? RegistryUsername = null,
    string? RegistryPassword = null,
    string? RegistrySecretName = null,
    string? RegistryConfigJson = null
);

public record RollbackHelmReleaseRequestDto(
    int Revision,
    bool CleanupOnFail = false,
    bool Wait = false,
    int TimeoutSeconds = 300
);

public record HelmOperationResultDto(
    bool Success,
    string Message,
    string? ReleaseName = null,
    int? Revision = null,
    string? Output = null
);

public record HelmCatalogItemDto(
    string Id,
    string Name,
    string Category,
    string Description,
    string RepoUrl,
    string ChartName,
    string DefaultNamespace,
    string DefaultValuesYaml,
    string Icon,
    string? OfficialUrl = null
);

public record HelmRepositoryDto(
    string Name,
    string Url
);

public record SetHelmReleaseRepositoryRequestDto(string? RepoUrl);

public record SetHelmReleaseRepositoryResultDto(
    bool Success,
    string Message,
    string? RepoUrl = null,
    HelmChartUpdateInfoDto? UpdateInfo = null
);

public record SetHelmReleaseAuthRequestDto(
    string AuthType, // "none" | "secret" | "credentials"
    string? RegistrySecretName = null,
    string? RegistryUsername = null,
    string? RegistryPassword = null
);

public record SetHelmReleaseAuthResultDto(
    bool Success,
    string Message,
    HelmReleaseAuthDto? RegistryAuth = null,
    HelmChartUpdateInfoDto? UpdateInfo = null
);
