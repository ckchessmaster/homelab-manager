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
    List<string>? AvailableVersions = null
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
    string? RepoUrl = null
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
    string? ComputedValuesYaml = null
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
    string? RegistryConfigJson = null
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
