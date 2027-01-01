using ControlPlane.Api.Features.Adapters.Kubernetes.Helm;
using Xunit;

namespace ControlPlane.Api.Tests;

public class HelmClientTests
{
    [Fact]
    public void SanitizeHelmOutput_RemovesInsecureKubeconfigWarnings()
    {
        var rawOutput = """
        WARNING: Kubernetes configuration file is group-readable. This is insecure. Location: /tmp/helm-kc-1234.yaml
        WARNING: Kubernetes configuration file is world-readable. This is insecure. Location: /tmp/helm-kc-1234.yaml
        Error: failed pre-install: 1 error occurred:
            * job zitadel-init failed: DeadlineExceeded
        """;

        var sanitized = HelmClient.SanitizeHelmOutput(rawOutput);

        Assert.DoesNotContain("WARNING: Kubernetes configuration file is group-readable", sanitized);
        Assert.DoesNotContain("WARNING: Kubernetes configuration file is world-readable", sanitized);
        Assert.Contains("job zitadel-init failed: DeadlineExceeded", sanitized);
    }

    [Fact]
    public void SanitizeHelmOutput_PreservesNormalOutput()
    {
        var normal = "Release 'zitadel' installed/upgraded successfully.\nSTATUS: deployed";
        var sanitized = HelmClient.SanitizeHelmOutput(normal);
        Assert.Equal(normal, sanitized);
    }

    [Fact]
    public void SanitizeHelmOutput_MasksMultiplePasswords()
    {
        var raw = "Error: UNAUTHORIZED to ghcr.io while using ghp_primaryToken123 and fallback ghp_secondaryToken456";
        var sanitized = HelmClient.SanitizeHelmOutput(raw, new[] { "ghp_primaryToken123", "ghp_secondaryToken456" });

        Assert.DoesNotContain("ghp_primaryToken123", sanitized);
        Assert.DoesNotContain("ghp_secondaryToken456", sanitized);
        Assert.Contains("********", sanitized);
        Assert.Contains("UNAUTHORIZED", sanitized);
    }

    [Fact]
    public void CollectSecretsToMask_IncludesExplicitPasswordAndDockerConfigPasswords()
    {
        var dockerConfig = """
        {
          "auths": {
            "ghcr.io": { "username": "user", "password": "ghp_fromSecretJson", "auth": "dXNlcjpnaHBfZnJvbVNlY3JldEpzb24=" },
            "https://registry.example.com": { "username": "u2", "auth": "dTI6cmVnLXBhc3MtMg==" }
          }
        }
        """;

        var request = new InstallHelmReleaseRequestDto(
            "rr", "apps", "rr-chart", "oci://ghcr.io/org/charts",
            RegistryUsername: "user",
            RegistryPassword: "ghp_explicitPass",
            RegistryConfigJson: dockerConfig);

        var secrets = HelmClient.CollectSecretsToMask(request);

        Assert.Contains("ghp_explicitPass", secrets);
        Assert.Contains("ghp_fromSecretJson", secrets);
        Assert.Contains("reg-pass-2", secrets);
    }

    [Fact]
    public void CollectSecretsToMask_HandlesRequestWithoutSecrets()
    {
        var request = new InstallHelmReleaseRequestDto("rr", "apps", "rr-chart");
        var secrets = HelmClient.CollectSecretsToMask(request);
        Assert.DoesNotContain((string?)null, secrets);
        Assert.All(secrets, s => Assert.False(string.IsNullOrWhiteSpace(s)));
    }

    [Fact]
    public void FindKubectlPath_ExecutesWithoutException()
    {
        // Should not throw, returns null or valid path string
        var path = HelmClient.FindKubectlPath();
        if (path != null)
        {
            Assert.True(File.Exists(path));
        }
    }

    [Fact]
    public void BuildInstallArguments_IncludesReuseValues_WhenRequested()
    {
        var request = new InstallHelmReleaseRequestDto(
            ReleaseName: "my-app",
            Namespace: "prod",
            ChartName: "my-chart",
            ReuseValues: true
        );

        var args = HelmClient.BuildInstallArguments(request);

        Assert.Contains("--reuse-values", args);
        Assert.DoesNotContain("--reset-values", args);
        Assert.Contains("upgrade --install \"my-app\" \"my-chart\"", args);
    }

    [Fact]
    public void BuildInstallArguments_IncludesResetValues_WhenRequested()
    {
        var request = new InstallHelmReleaseRequestDto(
            ReleaseName: "my-app",
            Namespace: "prod",
            ChartName: "my-chart",
            ResetValues: true
        );

        var args = HelmClient.BuildInstallArguments(request);

        Assert.Contains("--reset-values", args);
        Assert.DoesNotContain("--reuse-values", args);
    }

    [Fact]
    public void BuildInstallArguments_IncludesValuesFile_WhenProvided()
    {
        var request = new InstallHelmReleaseRequestDto(
            ReleaseName: "my-app",
            Namespace: "prod",
            ChartName: "my-chart"
        );

        var args = HelmClient.BuildInstallArguments(request, tempValuesFile: "/tmp/helm-vals-123.yaml");

        Assert.Contains("--values \"/tmp/helm-vals-123.yaml\"", args);
    }

    [Fact]
    public void BuildInstallArguments_HandlesOciRepoUrl_WithoutRepoFlag()
    {
        var request = new InstallHelmReleaseRequestDto(
            ReleaseName: "controlplane",
            Namespace: "controlplane",
            ChartName: "controlplane",
            RepoUrl: "oci://ghcr.io/ckchessmaster/charts/controlplane",
            Version: "1.2.0"
        );

        var args = HelmClient.BuildInstallArguments(request);

        Assert.Contains("upgrade --install \"controlplane\" \"oci://ghcr.io/ckchessmaster/charts/controlplane\"", args);
        Assert.DoesNotContain("--repo", args);
        Assert.Contains("--version \"1.2.0\"", args);
    }

    [Fact]
    public void BuildInstallArguments_HandlesOciBaseRepoUrl_AppendsChartName()
    {
        var request = new InstallHelmReleaseRequestDto(
            ReleaseName: "controlplane",
            Namespace: "controlplane",
            ChartName: "controlplane",
            RepoUrl: "oci://ghcr.io/ckchessmaster/charts",
            Version: "1.2.0"
        );

        var args = HelmClient.BuildInstallArguments(request);

        Assert.Contains("upgrade --install \"controlplane\" \"oci://ghcr.io/ckchessmaster/charts/controlplane\"", args);
        Assert.DoesNotContain("--repo", args);
    }

    [Fact]
    public void BuildInstallArguments_HandlesDirectOciChartName_WithoutRepoFlag()
    {
        var request = new InstallHelmReleaseRequestDto(
            ReleaseName: "controlplane",
            Namespace: "controlplane",
            ChartName: "oci://ghcr.io/ckchessmaster/charts/controlplane",
            Version: "1.2.0"
        );

        var args = HelmClient.BuildInstallArguments(request);

        Assert.Contains("upgrade --install \"controlplane\" \"oci://ghcr.io/ckchessmaster/charts/controlplane\"", args);
        Assert.DoesNotContain("--repo", args);
    }

    [Fact]
    public void BuildInstallArguments_IncludesRegistryConfig_WhenProvided()
    {
        var request = new InstallHelmReleaseRequestDto(
            ReleaseName: "trading-platform",
            Namespace: "trading",
            ChartName: "oci://ghcr.io/ckchessmaster/charts/trading-platform",
            Version: "1.0.0"
        );

        var args = HelmClient.BuildInstallArguments(request, tempRegistryConfigFile: "/tmp/helm-reg-999.json");

        Assert.Contains("--registry-config \"/tmp/helm-reg-999.json\"", args);
        Assert.DoesNotContain("--username", args);
        Assert.DoesNotContain("--password", args);
    }

    [Fact]
    public void BuildInstallArguments_IncludesUsernameAndPassword_ForClassicHttpRepo()
    {
        var request = new InstallHelmReleaseRequestDto(
            ReleaseName: "my-app",
            Namespace: "prod",
            ChartName: "my-app",
            RepoUrl: "https://nexus.homelab.local/repository/helm-private",
            RegistryUsername: "admin",
            RegistryPassword: "secret-password"
        );

        var args = HelmClient.BuildInstallArguments(request);

        Assert.Contains("--repo \"https://nexus.homelab.local/repository/helm-private\"", args);
        Assert.Contains("--username \"admin\"", args);
        Assert.Contains("--password \"secret-password\"", args);
        Assert.Contains("--pass-credentials", args);
    }

    [Fact]
    public void RegistryCredentialStore_GeneratesValidDockerConfigJson()
    {
        var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger<RegistryCredentialStore>.Instance;
        var store = new RegistryCredentialStore(logger);

        var json = store.GenerateDockerConfigJson("ghcr.io", "ckchessmaster", "ghp_mocktoken123");

        Assert.Contains("\"ghcr.io\"", json);
        Assert.Contains("\"https://ghcr.io\"", json);
        Assert.Contains("\"ckchessmaster\"", json);
        Assert.Contains("\"ghp_mocktoken123\"", json);
    }

    [Fact]
    public void RegistryCredentialStore_NormalizesHostnames_AndParsesDockerConfig()
    {
        var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger<RegistryCredentialStore>.Instance;
        var store = new RegistryCredentialStore(logger);

        var rawConfig = """
        {
          "auths": {
            "ghcr.io": {
              "username": "testuser",
              "password": "testpassword"
            }
          }
        }
        """;

        store.RegisterDockerConfig(rawConfig);
        var creds = store.TryGetCredentials("oci://ghcr.io/myorg/myrepo");

        Assert.NotNull(creds);
        Assert.Equal("testuser", creds.Value.Username);
        Assert.Equal("testpassword", creds.Value.Password);
    }

    [Fact]
    public void SanitizeHelmOutput_MasksProvidedPassword()
    {
        var output = "Error: Authentication failed for secret-pat-12345 when connecting to ghcr.io";
        var sanitized = HelmClient.SanitizeHelmOutput(output, "secret-pat-12345");

        Assert.DoesNotContain("secret-pat-12345", sanitized);
        Assert.Contains("********", sanitized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("NULL")]
    [InlineData("~")]
    [InlineData("---\nnull\n")]
    [InlineData("---\n{}\n")]
    [InlineData("---\n")]
    [InlineData("---")]
    public void NormalizeValuesYaml_ReturnsNull_ForEmptyOrPlaceholderYaml(string? yaml)
    {
        Assert.Null(HelmClient.NormalizeValuesYaml(yaml));
    }

    [Fact]
    public void NormalizeValuesYaml_PreservesNonEmptyYamlVerbatim()
    {
        var yaml = "image:\n  repository: nginx\n  tag: 1.0.2";
        Assert.Equal(yaml, HelmClient.NormalizeValuesYaml(yaml));
    }

    [Fact]
    public void NormalizeValuesYaml_PreservesYamlWithNullFieldValues()
    {
        var yaml = "image:\n  tag: null\n  pullPolicy: IfNotPresent";
        Assert.Equal(yaml, HelmClient.NormalizeValuesYaml(yaml));
    }

    [Fact]
    public void NormalizeValuesYaml_PreservesNonEmptyYamlAfterDocumentMarker()
    {
        var yaml = "---\nreplicaCount: 1";
        Assert.Equal(yaml, HelmClient.NormalizeValuesYaml(yaml));
    }

    [Fact]
    public void BuildInstallArguments_ResetValuesWithNoValuesYaml_EmitsResetFlagOnly()
    {
        var request = new InstallHelmReleaseRequestDto(
            ReleaseName: "my-app",
            Namespace: "prod",
            ChartName: "my-chart",
            ValuesYaml: null,
            ResetValues: true
        );

        var args = HelmClient.BuildInstallArguments(request);

        Assert.Contains("--reset-values", args);
        Assert.DoesNotContain("--reuse-values", args);
        Assert.DoesNotContain("--values ", args);
    }

    [Theory]
    [InlineData("cert-manager-v1.14.4", "cert-manager", "v1.14.4")]
    [InlineData("ingress-nginx-4.10.0", "ingress-nginx", "4.10.0")]
    [InlineData("kube-prometheus-stack-58.2.0", "kube-prometheus-stack", "58.2.0")]
    [InlineData("my-app-v2-1.2.3", "my-app-v2", "1.2.3")]
    [InlineData("my-chart-1.2.3-rc.1", "my-chart", "1.2.3-rc.1")]
    public void ParseChartField_HandlesVPrefixedAndHyphenatedChartNames(
        string rawChart,
        string expectedName,
        string expectedVersion)
    {
        var (name, version) = HelmClient.ParseChartField(rawChart);

        Assert.Equal(expectedName, name);
        Assert.Equal(expectedVersion, version);
    }
}
