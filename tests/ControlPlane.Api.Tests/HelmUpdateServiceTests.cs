using System.Net;
using System.Text;
using System.Text.Json;
using ControlPlane.Api.Features.Adapters.Kubernetes.Helm;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ControlPlane.Api.Tests;

public class HelmUpdateServiceTests
{
    private class FakeHttpClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;

        public FakeHttpClientFactory(HttpMessageHandler handler)
        {
            _handler = handler;
        }

        public HttpClient CreateClient(string name)
        {
            return new HttpClient(_handler);
        }
    }

    private class MockHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public MockHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(_responder(request));
        }
    }

    [Fact]
    public async Task CheckChartUpdateAsync_DetectsOutdatedChart_FromArtifactHub()
    {
        // Mock Artifact Hub response for cert-manager with version 1.16.0
        var handler = new MockHttpMessageHandler(req =>
        {
            if (req.RequestUri != null && req.RequestUri.AbsoluteUri.Contains("artifacthub.io"))
            {
                var responseJson = JsonSerializer.Serialize(new
                {
                    packages = new[]
                    {
                        new
                        {
                            name = "cert-manager",
                            version = "1.16.0",
                            app_version = "v1.16.0",
                            official = true,
                            stars = 100,
                            repository = new
                            {
                                name = "jetstack",
                                url = "https://charts.jetstack.io",
                                verified_publisher = true
                            }
                        }
                    }
                });

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var cache = new MemoryCache(new MemoryCacheOptions());
        var factory = new FakeHttpClientFactory(handler);
        var service = new HelmUpdateService(factory, cache, NullLogger<HelmUpdateService>.Instance);

        // Current version is 1.12.0, newer is 1.16.0 -> minor update
        var result = await service.CheckChartUpdateAsync("cert-manager", "1.12.0", "v1.12.0");

        Assert.True(result.IsOutdated);
        Assert.Equal("1.16.0", result.LatestVersion);
        Assert.Equal("minor", result.UpdateType);
        Assert.Equal("v1.16.0", result.LatestAppVersion);
        Assert.Contains("Minor update available", result.Message);
    }

    [Fact]
    public async Task CheckChartUpdateAsync_ReportsUpToDate_WhenSameOrOlder()
    {
        var handler = new MockHttpMessageHandler(req =>
        {
            var responseJson = JsonSerializer.Serialize(new
            {
                packages = new[]
                {
                    new
                    {
                        name = "ingress-nginx",
                        version = "4.11.2",
                        app_version = "1.11.2",
                        official = true,
                        stars = 500,
                        repository = new
                        {
                            name = "ingress-nginx",
                            url = "https://kubernetes.github.io/ingress-nginx",
                            verified_publisher = true
                        }
                    }
                }
            });

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        });

        var cache = new MemoryCache(new MemoryCacheOptions());
        var factory = new FakeHttpClientFactory(handler);
        var service = new HelmUpdateService(factory, cache, NullLogger<HelmUpdateService>.Instance);

        var result = await service.CheckChartUpdateAsync("ingress-nginx", "4.11.2", "1.11.2");

        Assert.False(result.IsOutdated);
        Assert.Equal("4.11.2", result.LatestVersion);
        Assert.Null(result.UpdateType);
        Assert.Equal("Chart is up to date", result.Message);
    }

    [Fact]
    public async Task CheckChartUpdateAsync_SkipsPreReleaseCandidates_ForStableCurrent()
    {
        var handler = new MockHttpMessageHandler(req =>
        {
            var responseJson = JsonSerializer.Serialize(new
            {
                packages = new[]
                {
                    new
                    {
                        name = "longhorn",
                        version = "1.8.0-rc.1",
                        app_version = "v1.8.0-rc.1",
                        official = true,
                        stars = 300,
                        repository = new
                        {
                            name = "longhorn",
                            url = "https://charts.longhorn.io",
                            verified_publisher = true
                        }
                    }
                }
            });

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        });

        var cache = new MemoryCache(new MemoryCacheOptions());
        var factory = new FakeHttpClientFactory(handler);
        var service = new HelmUpdateService(factory, cache, NullLogger<HelmUpdateService>.Instance);

        var result = await service.CheckChartUpdateAsync("longhorn", "1.7.2", "v1.7.2");

        Assert.False(result.IsOutdated);
        Assert.Contains("candidate is pre-release", result.Message);
    }

    [Fact]
    public async Task CheckChartUpdateAsync_FallsBackToIndexYaml_WhenArtifactHubReturnsEmpty()
    {
        var sampleIndexYaml = """
        apiVersion: v1
        entries:
          custom-app:
            - version: 2.5.0
              appVersion: 1.0.0
              created: 2026-01-01T00:00:00Z
            - version: 2.4.0
              appVersion: 0.9.0
        """;

        var handler = new MockHttpMessageHandler(req =>
        {
            if (req.RequestUri != null && req.RequestUri.AbsoluteUri.Contains("index.yaml"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sampleIndexYaml, Encoding.UTF8, "text/yaml")
                };
            }

            // Artifact Hub returns empty packages
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"packages\":[]}", Encoding.UTF8, "application/json")
            };
        });

        var cache = new MemoryCache(new MemoryCacheOptions());
        var factory = new FakeHttpClientFactory(handler);
        var service = new HelmUpdateService(factory, cache, NullLogger<HelmUpdateService>.Instance);

        var result = await service.CheckChartUpdateAsync("custom-app", "2.4.0", "0.9.0", "https://charts.homelab.local");

        Assert.True(result.IsOutdated);
        Assert.Equal("2.5.0", result.LatestVersion);
        Assert.Equal("minor", result.UpdateType);
    }

    [Fact]
    public async Task CheckReleasesAsync_ChecksAllReleasesAndCachesResults()
    {
        int networkCalls = 0;
        var handler = new MockHttpMessageHandler(req =>
        {
            Interlocked.Increment(ref networkCalls);
            var uri = req.RequestUri?.AbsoluteUri ?? "";
            if (uri.Contains("index.yaml"))
            {
                const string indexYaml = """
                    entries:
                      pihole:
                      - apiVersion: v2
                        appVersion: "2024.10.0"
                        version: "2.30.0"
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(indexYaml, Encoding.UTF8, "text/yaml")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var cache = new MemoryCache(new MemoryCacheOptions());
        var factory = new FakeHttpClientFactory(handler);
        var service = new HelmUpdateService(factory, cache, NullLogger<HelmUpdateService>.Instance);

        var releases = new List<HelmReleaseSummaryDto>
        {
            new("pihole-primary", "pihole", 1, DateTimeOffset.UtcNow, "deployed", "pihole-2.28.0", "pihole", "2.28.0", "2024.07.0"),
            new("pihole-secondary", "pihole-sec", 2, DateTimeOffset.UtcNow, "deployed", "pihole-2.28.0", "pihole", "2.28.0", "2024.07.0")
        };
        var hints = new Dictionary<string, string>
        {
            ["pihole/pihole-primary"] = "https://mojo2600.github.io/pihole-kubernetes",
            ["pihole-sec/pihole-secondary"] = "https://mojo2600.github.io/pihole-kubernetes"
        };

        var results = await service.CheckReleasesAsync(releases, hints);

        Assert.Equal(2, results.Count);
        Assert.True(results["pihole/pihole-primary"].IsOutdated);
        Assert.Equal("2.30.0", results["pihole/pihole-primary"].LatestVersion);
        Assert.True(results["pihole-sec/pihole-secondary"].IsOutdated);

        // Due to grouping by ChartName + Version + RepoUrl, only 1 network call should have occurred
        Assert.Equal(1, networkCalls);

        // Cached lookup immediately returns the item when scoped to the same repo
        var cached = service.GetCached("pihole", "2.28.0", "https://mojo2600.github.io/pihole-kubernetes");
        Assert.NotNull(cached);
        Assert.Equal("2.30.0", cached.LatestVersion);
    }

    [Fact]
    public async Task CheckChartUpdateAsync_DetectsOciChartUpdate_FromOciRegistryTags()
    {
        var handler = new MockHttpMessageHandler(req =>
        {
            var uri = req.RequestUri?.AbsoluteUri ?? "";

            // 1. Artifact Hub returns empty
            if (uri.Contains("artifacthub.io"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"packages\":[]}", Encoding.UTF8, "application/json")
                };
            }

            // 2. Token request
            if (uri.Contains("ghcr.io/token"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"token\":\"fake-oci-token\"}", Encoding.UTF8, "application/json")
                };
            }

            // 3. Tags list without auth -> 401 challenge
            if (uri.Contains("tags/list") && req.Headers.Authorization == null)
            {
                var unauthorized = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                unauthorized.Headers.Add("Www-Authenticate", "Bearer realm=\"https://ghcr.io/token\",service=\"ghcr.io\",scope=\"repository:ckchessmaster/charts/controlplane:pull\"");
                return unauthorized;
            }

            // 4. Tags list with Bearer auth -> return tag list
            if (uri.Contains("tags/list") && req.Headers.Authorization?.Parameter == "fake-oci-token")
            {
                var tagsJson = JsonSerializer.Serialize(new
                {
                    name = "ckchessmaster/charts/controlplane",
                    tags = new[] { "1.0.0", "1.2.0", "1.2.3" }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(tagsJson, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var cache = new MemoryCache(new MemoryCacheOptions());
        var factory = new FakeHttpClientFactory(handler);
        var service = new HelmUpdateService(factory, cache, NullLogger<HelmUpdateService>.Instance);

        var result = await service.CheckChartUpdateAsync(
            "controlplane",
            "1.2.0",
            "1.2.0",
            "oci://ghcr.io/ckchessmaster/charts/controlplane");

        Assert.True(result.IsOutdated);
        Assert.Equal("1.2.3", result.LatestVersion);
        Assert.Equal("patch", result.UpdateType);
        Assert.Contains("Patch update available: 1.2.0 -> 1.2.3", result.Message);
        Assert.NotNull(result.AvailableVersions);
        Assert.Contains("1.2.3", result.AvailableVersions!);
    }

    [Fact]
    public async Task CheckChartUpdateAsync_ResolvesControlPlaneFromCuratedCatalog_WhenRepoUrlIsNull()
    {
        var handler = new MockHttpMessageHandler(req =>
        {
            var uri = req.RequestUri?.AbsoluteUri ?? "";
            if (uri.Contains("artifacthub.io"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"packages\":[]}", Encoding.UTF8, "application/json")
                };
            }

            if (uri.Contains("ghcr.io/token"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"token\":\"fake-oci-token\"}", Encoding.UTF8, "application/json")
                };
            }

            if (uri.Contains("tags/list") && req.Headers.Authorization == null)
            {
                var unauthorized = new HttpResponseMessage(HttpStatusCode.Unauthorized);
                unauthorized.Headers.Add("Www-Authenticate", "Bearer realm=\"https://ghcr.io/token\",service=\"ghcr.io\",scope=\"repository:ckchessmaster/charts/controlplane:pull\"");
                return unauthorized;
            }

            if (uri.Contains("tags/list") && req.Headers.Authorization?.Parameter == "fake-oci-token")
            {
                var tagsJson = JsonSerializer.Serialize(new
                {
                    name = "ckchessmaster/charts/controlplane",
                    tags = new[] { "1.0.0", "1.2.0", "1.2.3" }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(tagsJson, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var cache = new MemoryCache(new MemoryCacheOptions());
        var factory = new FakeHttpClientFactory(handler);
        var service = new HelmUpdateService(factory, cache, NullLogger<HelmUpdateService>.Instance);

        // repoUrl is null, but "controlplane" is in CuratedCatalog with oci://ghcr.io/ckchessmaster/charts/controlplane
        var result = await service.CheckChartUpdateAsync("controlplane", "1.2.0", "1.2.0", repoUrl: null);

        Assert.True(result.IsOutdated);
        Assert.Equal("1.2.3", result.LatestVersion);
        Assert.Equal("oci://ghcr.io/ckchessmaster/charts/controlplane", result.RepoUrl);
    }

    [Fact]
    public async Task CheckChartUpdateAsync_UsesTsQueryWeb_AndPrefersHighStarOfficialOverVerifiedMirror()
    {
        string? capturedSearchUri = null;
        var handler = new MockHttpMessageHandler(req =>
        {
            var uri = req.RequestUri?.AbsoluteUri ?? "";
            if (uri.Contains("artifacthub.io/api/v1/packages/search"))
            {
                capturedSearchUri = uri;
                var responseJson = JsonSerializer.Serialize(new
                {
                    packages = new object[]
                    {
                        new
                        {
                            name = "longhorn",
                            version = "1.5.1",
                            app_version = "v1.5.0",
                            official = false,
                            deprecated = false,
                            stars = 1,
                            production_organizations_count = 0,
                            repository = new
                            {
                                name = "samipsolutions",
                                url = "https://helm.samipsolutions.fi",
                                verified_publisher = true
                            }
                        },
                        new
                        {
                            name = "longhorn",
                            version = "1.13.0",
                            app_version = "v1.13.0",
                            official = false,
                            deprecated = false,
                            stars = 227,
                            production_organizations_count = 5,
                            repository = new
                            {
                                name = "longhorn",
                                url = "https://charts.longhorn.io",
                                verified_publisher = false
                            }
                        }
                    }
                });

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var cache = new MemoryCache(new MemoryCacheOptions());
        var factory = new FakeHttpClientFactory(handler);
        var service = new HelmUpdateService(factory, cache, NullLogger<HelmUpdateService>.Instance);

        var result = await service.CheckChartUpdateAsync("longhorn", "1.10.0", "v1.10.0");

        Assert.NotNull(capturedSearchUri);
        Assert.Contains("ts_query_web=longhorn", capturedSearchUri);
        Assert.DoesNotContain("&name=", capturedSearchUri);
        Assert.True(result.IsOutdated);
        Assert.Equal("1.13.0", result.LatestVersion);
        Assert.Equal("https://charts.longhorn.io", result.RepoUrl);
    }

    [Fact]
    public async Task CheckChartUpdateAsync_FallsBackToAvailableVersions_WhenTopArtifactHubVersionIsPreRelease()
    {
        var handler = new MockHttpMessageHandler(req =>
        {
            var uri = req.RequestUri?.AbsoluteUri ?? "";
            if (uri.Contains("artifacthub.io/api/v1/packages/search"))
            {
                var searchJson = JsonSerializer.Serialize(new
                {
                    packages = new[]
                    {
                        new
                        {
                            name = "cilium",
                            version = "1.21.0-pre.4",
                            app_version = "1.21.0-pre.4",
                            official = true,
                            deprecated = false,
                            stars = 202,
                            production_organizations_count = 7,
                            repository = new
                            {
                                name = "cilium",
                                url = "https://helm.cilium.io/",
                                verified_publisher = true
                            }
                        }
                    }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(searchJson, Encoding.UTF8, "application/json")
                };
            }

            if (uri.Contains("artifacthub.io/api/v1/packages/helm/cilium/cilium"))
            {
                var detailJson = JsonSerializer.Serialize(new
                {
                    available_versions = new[]
                    {
                        new { version = "1.21.0-pre.4" },
                        new { version = "1.20.4" },
                        new { version = "1.19.2" }
                    }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(detailJson, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var cache = new MemoryCache(new MemoryCacheOptions());
        var factory = new FakeHttpClientFactory(handler);
        var service = new HelmUpdateService(factory, cache, NullLogger<HelmUpdateService>.Instance);

        var result = await service.CheckChartUpdateAsync("cilium", "1.19.0", "1.19.0", repoUrl: "https://helm.cilium.io/");

        Assert.True(result.IsOutdated);
        Assert.Equal("1.20.4", result.LatestVersion);
        Assert.Equal("minor", result.UpdateType);
    }

    [Fact]
    public async Task CheckChartUpdateAsync_IndexYamlHandlesOver2000Lines_StopsAtNextChart_AndSelectsHighestStable()
    {
        var sb = new StringBuilder();
        sb.AppendLine("apiVersion: v1");
        sb.AppendLine("entries:");
        sb.AppendLine("  earlier-chart:");
        for (int i = 0; i < 1200; i++)
        {
            sb.AppendLine($"    - version: 0.0.{i}");
            sb.AppendLine($"      appVersion: 0.0.{i}");
        }
        // Target chart appears well past line 2,000 and lists versions oldest-first
        sb.AppendLine("  target-chart:");
        sb.AppendLine("    - appVersion: 1.0.0");
        sb.AppendLine("      version: 1.0.0");
        sb.AppendLine("    - appVersion: 1.2.5");
        sb.AppendLine("      version: 1.2.5");
        sb.AppendLine("    - appVersion: 2.0.0-rc.1");
        sb.AppendLine("      version: 2.0.0-rc.1");
        // Next chart under entries: must NOT bleed into target-chart
        sb.AppendLine("  unrelated-next-chart:");
        sb.AppendLine("    - version: 99.0.0");
        sb.AppendLine("      appVersion: 99.0.0");

        var handler = new MockHttpMessageHandler(req =>
        {
            var uri = req.RequestUri?.AbsoluteUri ?? "";
            if (uri.Contains("index.yaml"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sb.ToString(), Encoding.UTF8, "text/yaml")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"packages\":[]}", Encoding.UTF8, "application/json")
            };
        });

        var cache = new MemoryCache(new MemoryCacheOptions());
        var factory = new FakeHttpClientFactory(handler);
        var service = new HelmUpdateService(factory, cache, NullLogger<HelmUpdateService>.Instance);

        var result = await service.CheckChartUpdateAsync("target-chart", "1.0.0", "1.0.0", "https://charts.homelab.local");

        Assert.True(result.IsOutdated);
        Assert.Equal("1.2.5", result.LatestVersion);
        Assert.Equal("1.2.5", result.LatestAppVersion);
        Assert.DoesNotContain("99.0.0", result.AvailableVersions!);
    }

    [Fact]
    public async Task CheckChartUpdateAsync_OciNormalizesDockerIoAndSkipsPreReleaseTags()
    {
        string? requestedTagsUrl = null;
        var handler = new MockHttpMessageHandler(req =>
        {
            var uri = req.RequestUri?.AbsoluteUri ?? "";
            if (uri.Contains("artifacthub.io"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"packages\":[]}", Encoding.UTF8, "application/json")
                };
            }

            if (uri.Contains("registry-1.docker.io/v2/bitnamicharts/redis/tags/list"))
            {
                requestedTagsUrl = uri;
                var tagsJson = JsonSerializer.Serialize(new
                {
                    name = "bitnamicharts/redis",
                    tags = new[] { "19.0.0", "20.1.0", "21.0.0-beta.1" }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(tagsJson, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var cache = new MemoryCache(new MemoryCacheOptions());
        var factory = new FakeHttpClientFactory(handler);
        var service = new HelmUpdateService(factory, cache, NullLogger<HelmUpdateService>.Instance);

        var result = await service.CheckChartUpdateAsync("redis", "19.0.0", "7.2.0", "oci://docker.io/bitnamicharts/redis");

        Assert.NotNull(requestedTagsUrl);
        Assert.True(result.IsOutdated);
        Assert.Equal("20.1.0", result.LatestVersion);
    }

    [Fact]
    public async Task CheckReleasesAsync_UsesRepoHints_AndSeparatesSameChartAcrossDifferentRepos()
    {
        var handler = new MockHttpMessageHandler(req =>
        {
            var uri = req.RequestUri?.AbsoluteUri ?? "";
            if (uri.Contains("repo-a.local/index.yaml"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("entries:\n  mychart:\n    - version: 1.5.0\n", Encoding.UTF8, "text/yaml")
                };
            }
            if (uri.Contains("repo-b.local/index.yaml"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("entries:\n  mychart:\n    - version: 1.2.0\n", Encoding.UTF8, "text/yaml")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"packages\":[]}", Encoding.UTF8, "application/json")
            };
        });

        var cache = new MemoryCache(new MemoryCacheOptions());
        var factory = new FakeHttpClientFactory(handler);
        var service = new HelmUpdateService(factory, cache, NullLogger<HelmUpdateService>.Instance);

        var releases = new List<HelmReleaseSummaryDto>
        {
            new("rel-a", "ns-a", 1, DateTimeOffset.UtcNow, "deployed", "mychart-1.2.0", "mychart", "1.2.0", "1.0.0"),
            new("rel-b", "ns-b", 1, DateTimeOffset.UtcNow, "deployed", "mychart-1.2.0", "mychart", "1.2.0", "1.0.0")
        };
        var hints = new Dictionary<string, string>
        {
            ["ns-a/rel-a"] = "https://repo-a.local",
            ["ns-b/rel-b"] = "https://repo-b.local"
        };

        var results = await service.CheckReleasesAsync(releases, hints);

        Assert.True(results["ns-a/rel-a"].IsOutdated);
        Assert.Equal("1.5.0", results["ns-a/rel-a"].LatestVersion);
        Assert.False(results["ns-b/rel-b"].IsOutdated);
        Assert.Equal("1.2.0", results["ns-b/rel-b"].LatestVersion);
    }

    [Fact]
    public async Task CheckChartUpdateAsync_UnpinnedNonCatalogChart_MakesZeroHttpCallsAndReturnsUnverified()
    {
        int networkCalls = 0;
        var handler = new MockHttpMessageHandler(_ =>
        {
            Interlocked.Increment(ref networkCalls);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"packages\":[]}", Encoding.UTF8, "application/json")
            };
        });

        var service = new HelmUpdateService(new FakeHttpClientFactory(handler), new MemoryCache(new MemoryCacheOptions()), NullLogger<HelmUpdateService>.Instance);

        var result = await service.CheckChartUpdateAsync("promtail", "6.16.6", "2.9.3", repoUrl: null);

        Assert.Equal(0, networkCalls);
        Assert.False(result.IsOutdated);
        Assert.Null(result.LatestVersion);
        Assert.Null(result.RepoUrl);
        Assert.Contains("No repository URL configured", result.Message);
    }

    [Fact]
    public async Task CheckChartUpdateAsync_PinnedRepo_UsesIndexYamlDirectlyAndNeverFlagsCollidingArtifactHubVersion()
    {
        var handler = new MockHttpMessageHandler(req =>
        {
            var uri = req.RequestUri?.AbsoluteUri ?? "";
            if (uri.Contains("utkuozdemir.org/helm-charts/index.yaml"))
            {
                const string indexYaml = """
                    apiVersion: v1
                    entries:
                      nvidia-gpu-exporter:
                      - apiVersion: v2
                        appVersion: 1.4.1
                        version: 1.0.2
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(indexYaml, Encoding.UTF8, "text/yaml")
                };
            }

            if (uri.Contains("artifacthub.io"))
            {
                var hubJson = JsonSerializer.Serialize(new
                {
                    packages = new[]
                    {
                        new
                        {
                            name = "nvidia-gpu-exporter",
                            version = "3.2.0",
                            app_version = "3.2.0",
                            official = false,
                            deprecated = false,
                            stars = 99,
                            repository = new { name = "other-repo", url = "https://other.example.com/charts", verified_publisher = true }
                        }
                    }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(hubJson, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var service = new HelmUpdateService(new FakeHttpClientFactory(handler), new MemoryCache(new MemoryCacheOptions()), NullLogger<HelmUpdateService>.Instance);

        var result = await service.CheckChartUpdateAsync("nvidia-gpu-exporter", "1.0.2", "1.4.1", "https://utkuozdemir.org/helm-charts");

        Assert.False(result.IsOutdated);
        Assert.Equal("1.0.2", result.LatestVersion);
        Assert.Equal("https://utkuozdemir.org/helm-charts", result.RepoUrl);
    }

    [Fact]
    public async Task CheckChartUpdateAsync_PinnedRepoIndexFailsAndNoExactArtifactHubMatch_ReturnsUnverified()
    {
        var handler = new MockHttpMessageHandler(req =>
        {
            var uri = req.RequestUri?.AbsoluteUri ?? "";
            if (uri.Contains("artifacthub.io"))
            {
                var hubJson = JsonSerializer.Serialize(new
                {
                    packages = new[]
                    {
                        new
                        {
                            name = "nvidia-gpu-exporter",
                            version = "3.2.0",
                            app_version = "3.2.0",
                            official = true,
                            deprecated = false,
                            stars = 500,
                            repository = new { name = "unrelated", url = "https://unrelated.example.com/charts", verified_publisher = true }
                        }
                    }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(hubJson, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var service = new HelmUpdateService(new FakeHttpClientFactory(handler), new MemoryCache(new MemoryCacheOptions()), NullLogger<HelmUpdateService>.Instance);

        var result = await service.CheckChartUpdateAsync("nvidia-gpu-exporter", "1.0.2", "1.4.1", "https://utkuozdemir.org/helm-charts");

        Assert.False(result.IsOutdated);
        Assert.Null(result.LatestVersion);
        Assert.Equal("https://utkuozdemir.org/helm-charts", result.RepoUrl);
        Assert.Contains("not found in repository", result.Message);
    }

    [Fact]
    public async Task GetCached_IsolatesSameChartAndVersionByRepoUrlAndUnpinnedState()
    {
        var handler = new MockHttpMessageHandler(req =>
        {
            var uri = req.RequestUri?.AbsoluteUri ?? "";
            if (uri.Contains("repo-a.local/index.yaml"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("entries:\n  shared:\n  - version: 2.0.0\n", Encoding.UTF8, "text/yaml")
                };
            }
            if (uri.Contains("repo-b.local/index.yaml"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("entries:\n  shared:\n  - version: 1.0.0\n", Encoding.UTF8, "text/yaml")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var service = new HelmUpdateService(new FakeHttpClientFactory(handler), new MemoryCache(new MemoryCacheOptions()), NullLogger<HelmUpdateService>.Instance);

        await service.CheckChartUpdateAsync("shared", "1.0.0", "1.0.0", "https://repo-a.local");
        await service.CheckChartUpdateAsync("shared", "1.0.0", "1.0.0", "https://repo-b.local");
        await service.CheckChartUpdateAsync("shared", "1.0.0", "1.0.0", null);

        var cachedA = service.GetCached("shared", "1.0.0", "https://repo-a.local/");
        var cachedB = service.GetCached("shared", "1.0.0", "https://repo-b.local");
        var cachedUnpinned = service.GetCached("shared", "1.0.0", null);

        Assert.NotNull(cachedA);
        Assert.True(cachedA!.IsOutdated);
        Assert.Equal("2.0.0", cachedA.LatestVersion);

        Assert.NotNull(cachedB);
        Assert.False(cachedB!.IsOutdated);
        Assert.Equal("1.0.0", cachedB.LatestVersion);

        Assert.NotNull(cachedUnpinned);
        Assert.Null(cachedUnpinned!.LatestVersion);
        Assert.Null(cachedUnpinned.RepoUrl);
    }

    [Fact]
    public async Task CheckChartUpdateAsync_IndexYamlIgnoresNestedDependencyVersionsInCompactGoYaml()
    {
        const string indexYaml = """
            apiVersion: v1
            entries:
              promtail:
              - apiVersion: v2
                appVersion: 2.9.3
                dependencies:
                - name: loki
                  version: 99.0.0
                version: 6.16.6
              - apiVersion: v2
                appVersion: 2.9.2
                version: 6.16.5
            generated: "2026-10-01T00:00:00Z"
            """;

        var handler = new MockHttpMessageHandler(req =>
        {
            var uri = req.RequestUri?.AbsoluteUri ?? "";
            if (uri.Contains("index.yaml"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(indexYaml, Encoding.UTF8, "text/yaml")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var service = new HelmUpdateService(new FakeHttpClientFactory(handler), new MemoryCache(new MemoryCacheOptions()), NullLogger<HelmUpdateService>.Instance);

        var result = await service.CheckChartUpdateAsync("promtail", "6.16.6", "2.9.3", "https://grafana.github.io/helm-charts");

        Assert.False(result.IsOutdated);
        Assert.Equal("6.16.6", result.LatestVersion);
        Assert.DoesNotContain("99.0.0", result.AvailableVersions!);
    }

    [Fact]
    public async Task GetChartVersionsAsync_ReturnsEmptyWhenUnpinned_AndQueriesIndexYamlFirstWhenPinned()
    {
        int networkCalls = 0;
        var handler = new MockHttpMessageHandler(req =>
        {
            Interlocked.Increment(ref networkCalls);
            var uri = req.RequestUri?.AbsoluteUri ?? "";
            if (uri.Contains("grafana.github.io/helm-charts/index.yaml"))
            {
                const string indexYaml = """
                    entries:
                      promtail:
                      - version: 6.16.6
                      - version: 6.15.0
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(indexYaml, Encoding.UTF8, "text/yaml")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var service = new HelmUpdateService(new FakeHttpClientFactory(handler), new MemoryCache(new MemoryCacheOptions()), NullLogger<HelmUpdateService>.Instance);

        var unpinned = await service.GetChartVersionsAsync("promtail", null);
        Assert.Empty(unpinned);
        Assert.Equal(0, networkCalls);

        var pinned = await service.GetChartVersionsAsync("promtail", "https://grafana.github.io/helm-charts");
        Assert.Equal(new[] { "6.16.6", "6.15.0" }, pinned);
        Assert.Equal(1, networkCalls);
    }

    // --- Per-release registry authentication (HelmRegistryAuthContext) ---

    private const string OciRepoUrl = "oci://ghcr.io/ckchessmaster/charts/resilience-reset";

    private static string BasicHeader(string username, string password) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));

    private static HttpResponseMessage BearerChallenge()
    {
        var unauthorized = new HttpResponseMessage(HttpStatusCode.Unauthorized);
        unauthorized.Headers.Add("Www-Authenticate",
            "Bearer realm=\"https://ghcr.io/token\",service=\"ghcr.io\",scope=\"repository:ckchessmaster/charts/resilience-reset:pull\"");
        return unauthorized;
    }

    [Fact]
    public async Task CheckChartUpdateAsync_OciPerReleaseCredentials_SendsBasicOnTokenExchange_AndDetectsNewerTag()
    {
        string? capturedTokenAuth = null;
        var handler = new MockHttpMessageHandler(req =>
        {
            var uri = req.RequestUri?.AbsoluteUri ?? "";

            if (uri.Contains("ghcr.io/token"))
            {
                capturedTokenAuth = req.Headers.Authorization?.ToString();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"token\":\"fake-oci-token\"}", Encoding.UTF8, "application/json")
                };
            }

            if (uri.Contains("tags/list") && req.Headers.Authorization == null)
            {
                return BearerChallenge();
            }

            if (uri.Contains("tags/list") && req.Headers.Authorization?.Parameter == "fake-oci-token")
            {
                var tagsJson = JsonSerializer.Serialize(new
                {
                    name = "ckchessmaster/charts/resilience-reset",
                    tags = new[] { "1.0.0", "1.2.0", "1.2.3" }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(tagsJson, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var service = new HelmUpdateService(new FakeHttpClientFactory(handler), new MemoryCache(new MemoryCacheOptions()), NullLogger<HelmUpdateService>.Instance);

        var result = await service.CheckChartUpdateAsync(
            "resilience-reset", "1.2.0", "1.2.0", OciRepoUrl,
            auth: new HelmRegistryAuthContext("creds:user:abc123", "user", "ghp_token"));

        Assert.True(result.IsOutdated);
        Assert.Equal("1.2.3", result.LatestVersion);
        Assert.False(result.AuthRequired);

        // The token exchange must carry the per-release Basic credentials.
        Assert.NotNull(capturedTokenAuth);
        Assert.Contains(BasicHeader("user", "ghp_token"), capturedTokenAuth);
    }

    [Fact]
    public async Task CheckChartUpdateAsync_OciDockerConfigJson_ExtractsHostCredentialsForTokenExchange()
    {
        string? capturedTokenAuth = null;
        var dockerConfigJson = JsonSerializer.Serialize(new
        {
            auths = new Dictionary<string, object>
            {
                ["ghcr.io"] = new { username = "dockeruser", password = "dockerpass" }
            }
        });

        var handler = new MockHttpMessageHandler(req =>
        {
            var uri = req.RequestUri?.AbsoluteUri ?? "";

            if (uri.Contains("ghcr.io/token"))
            {
                capturedTokenAuth = req.Headers.Authorization?.ToString();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"token\":\"fake-oci-token\"}", Encoding.UTF8, "application/json")
                };
            }

            if (uri.Contains("tags/list") && req.Headers.Authorization == null)
            {
                return BearerChallenge();
            }

            if (uri.Contains("tags/list") && req.Headers.Authorization?.Parameter == "fake-oci-token")
            {
                var tagsJson = JsonSerializer.Serialize(new
                {
                    tags = new[] { "1.2.0", "1.3.0" }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(tagsJson, Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var service = new HelmUpdateService(new FakeHttpClientFactory(handler), new MemoryCache(new MemoryCacheOptions()), NullLogger<HelmUpdateService>.Instance);

        var result = await service.CheckChartUpdateAsync(
            "resilience-reset", "1.2.0", "1.2.0", OciRepoUrl,
            auth: new HelmRegistryAuthContext("secret:ghcr-pull-secret:def456", DockerConfigJson: dockerConfigJson));

        Assert.True(result.IsOutdated);
        Assert.Equal("1.3.0", result.LatestVersion);
        Assert.NotNull(capturedTokenAuth);
        Assert.Contains(BasicHeader("dockeruser", "dockerpass"), capturedTokenAuth);
    }

    [Fact]
    public async Task CheckChartUpdateAsync_Oci401WithoutCredentials_ReportsAuthRequired_NotNotFound_NoHubFallback()
    {
        int artifactHubCalls = 0;
        var handler = new MockHttpMessageHandler(req =>
        {
            var uri = req.RequestUri?.AbsoluteUri ?? "";
            if (uri.Contains("artifacthub.io"))
            {
                Interlocked.Increment(ref artifactHubCalls);
            }

            if (uri.Contains("ghcr.io/token"))
            {
                // Private repository: anonymous token issuance is rejected.
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            if (uri.Contains("tags/list"))
            {
                return BearerChallenge();
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var service = new HelmUpdateService(new FakeHttpClientFactory(handler), new MemoryCache(new MemoryCacheOptions()), NullLogger<HelmUpdateService>.Instance);

        var result = await service.CheckChartUpdateAsync("resilience-reset", "1.2.0", "1.2.0", OciRepoUrl);

        Assert.True(result.AuthRequired);
        Assert.Null(result.LatestVersion);
        Assert.False(result.IsOutdated);
        Assert.Contains("Authentication required for", result.Message);
        Assert.Contains(OciRepoUrl, result.Message);
        Assert.DoesNotContain("not found in repository", result.Message);
        Assert.Equal(0, artifactHubCalls);
    }

    [Fact]
    public async Task CheckChartUpdateAsync_Oci401WithRejectedCredentials_ReportsAuthRequiredWithHttpStatus()
    {
        var handler = new MockHttpMessageHandler(req =>
        {
            var uri = req.RequestUri?.AbsoluteUri ?? "";

            if (uri.Contains("ghcr.io/token"))
            {
                // Credentials presented but rejected (expired PAT / wrong token).
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            if (uri.Contains("tags/list"))
            {
                return BearerChallenge();
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var service = new HelmUpdateService(new FakeHttpClientFactory(handler), new MemoryCache(new MemoryCacheOptions()), NullLogger<HelmUpdateService>.Instance);

        var result = await service.CheckChartUpdateAsync(
            "resilience-reset", "1.2.0", "1.2.0", OciRepoUrl,
            auth: new HelmRegistryAuthContext("creds:user:bad123", "user", "wrong-token"));

        Assert.True(result.AuthRequired);
        Assert.Contains("Authentication failed (HTTP 401)", result.Message);
        Assert.Contains("pull access", result.Message);
    }

    [Fact]
    public async Task CheckChartUpdateAsync_IndexYaml401_ReportsAuthRequired_NotFound()
    {
        int artifactHubCalls = 0;
        var handler = new MockHttpMessageHandler(req =>
        {
            var uri = req.RequestUri?.AbsoluteUri ?? "";
            if (uri.Contains("artifacthub.io"))
            {
                Interlocked.Increment(ref artifactHubCalls);
            }

            if (uri.Contains("index.yaml"))
            {
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var service = new HelmUpdateService(new FakeHttpClientFactory(handler), new MemoryCache(new MemoryCacheOptions()), NullLogger<HelmUpdateService>.Instance);

        var result = await service.CheckChartUpdateAsync("private-chart", "1.0.0", "1.0.0", "https://charts.homelab.local/private");

        Assert.True(result.AuthRequired);
        Assert.Null(result.LatestVersion);
        Assert.Contains("Authentication required for", result.Message);
        Assert.DoesNotContain("not found in repository", result.Message);
        Assert.Equal(0, artifactHubCalls);
    }

    [Fact]
    public async Task CheckChartUpdateAsync_ResolutionError_ShortCircuitAuthRequired_ZeroNetworkCalls()
    {
        int networkCalls = 0;
        var handler = new MockHttpMessageHandler(_ =>
        {
            Interlocked.Increment(ref networkCalls);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var service = new HelmUpdateService(new FakeHttpClientFactory(handler), new MemoryCache(new MemoryCacheOptions()), NullLogger<HelmUpdateService>.Instance);

        var result = await service.CheckChartUpdateAsync(
            "resilience-reset", "1.2.0", "1.2.0", OciRepoUrl,
            auth: new HelmRegistryAuthContext(
                "secret:ghcr-pull-secret:missing",
                ResolutionError: "Registry secret 'ghcr-pull-secret' was not found in namespace 'apps' (or 'default')."));

        Assert.True(result.AuthRequired);
        Assert.Equal("Registry secret 'ghcr-pull-secret' was not found in namespace 'apps' (or 'default').", result.Message);
        Assert.Equal(0, networkCalls);
    }

    [Fact]
    public async Task CheckChartUpdateAsync_DifferentAuthScopes_DoNotShareCacheEntries()
    {
        var handler = new MockHttpMessageHandler(req =>
        {
            var uri = req.RequestUri?.AbsoluteUri ?? "";

            if (uri.Contains("ghcr.io/token"))
            {
                // Only succeed when valid per-release credentials ride the token exchange.
                var auth = req.Headers.Authorization?.Parameter;
                if (auth == BasicHeader("gooduser", "goodtoken"))
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"token\":\"fake-oci-token\"}", Encoding.UTF8, "application/json")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            if (uri.Contains("tags/list") && req.Headers.Authorization == null)
            {
                return BearerChallenge();
            }

            if (uri.Contains("tags/list") && req.Headers.Authorization?.Parameter == "fake-oci-token")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { tags = new[] { "1.0.0", "1.9.0" } }), Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var service = new HelmUpdateService(new FakeHttpClientFactory(handler), new MemoryCache(new MemoryCacheOptions()), NullLogger<HelmUpdateService>.Instance);

        // Scope A: no credentials -> AuthRequired (negative-cached for scope A only).
        var scopeA = await service.CheckChartUpdateAsync("resilience-reset", "1.2.0", "1.2.0", OciRepoUrl);
        Assert.True(scopeA.AuthRequired);

        // Scope B: valid credentials -> real update info. Must NOT read scope A's cached 401.
        var scopeB = await service.CheckChartUpdateAsync(
            "resilience-reset", "1.2.0", "1.2.0", OciRepoUrl,
            auth: new HelmRegistryAuthContext("creds:gooduser:xyz789", "gooduser", "goodtoken"));
        Assert.True(scopeB.IsOutdated);
        Assert.Equal("1.9.0", scopeB.LatestVersion);
        Assert.False(scopeB.AuthRequired);

        // Scope A again: still AuthRequired from its own cache entry (not poisoned by scope B).
        var scopeAAgain = await service.CheckChartUpdateAsync("resilience-reset", "1.2.0", "1.2.0", OciRepoUrl);
        Assert.True(scopeAAgain.AuthRequired);

        // And the cached values are retrievable per scope.
        Assert.True(service.GetCached("resilience-reset", "1.2.0", OciRepoUrl)!.AuthRequired);
        Assert.False(service.GetCached("resilience-reset", "1.2.0", OciRepoUrl,
            new HelmRegistryAuthContext("creds:gooduser:xyz789"))!.AuthRequired);
    }

    [Fact]
    public async Task Invalidate_ClearsCachedResults_SoNextCheckHitsUpstreamAgain()
    {
        int networkCalls = 0;
        var handler = new MockHttpMessageHandler(req =>
        {
            Interlocked.Increment(ref networkCalls);
            var uri = req.RequestUri?.AbsoluteUri ?? "";
            if (uri.Contains("grafana.github.io/helm-charts/index.yaml"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        entries:
                          promtail:
                          - version: 6.16.6
                        """, Encoding.UTF8, "text/yaml")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var service = new HelmUpdateService(new FakeHttpClientFactory(handler), new MemoryCache(new MemoryCacheOptions()), NullLogger<HelmUpdateService>.Instance);

        var first = await service.CheckChartUpdateAsync("promtail", "6.15.0", "2.9.2", "https://grafana.github.io/helm-charts");
        Assert.True(first.IsOutdated);
        var callsAfterFirst = networkCalls;

        // Cached without a network hit.
        var cached = await service.CheckChartUpdateAsync("promtail", "6.15.0", "2.9.2", "https://grafana.github.io/helm-charts");
        Assert.Equal(callsAfterFirst, networkCalls);
        Assert.NotNull(service.GetCached("promtail", "6.15.0", "https://grafana.github.io/helm-charts"));

        service.Invalidate("promtail");

        Assert.Null(service.GetCached("promtail", "6.15.0", "https://grafana.github.io/helm-charts"));

        var afterInvalidate = await service.CheckChartUpdateAsync("promtail", "6.15.0", "2.9.2", "https://grafana.github.io/helm-charts");
        Assert.True(afterInvalidate.IsOutdated);
        Assert.True(networkCalls > callsAfterFirst);
    }

    [Fact]
    public async Task CheckReleasesAsync_PerReleaseAuthContexts_AppliedByNamespaceNameKey()
    {
        string? capturedTokenAuth = null;
        var handler = new MockHttpMessageHandler(req =>
        {
            var uri = req.RequestUri?.AbsoluteUri ?? "";

            if (uri.Contains("ghcr.io/token"))
            {
                capturedTokenAuth = req.Headers.Authorization?.Parameter;
                return capturedTokenAuth == BasicHeader("batchuser", "batchtoken")
                    ? new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"token\":\"fake-oci-token\"}", Encoding.UTF8, "application/json")
                    }
                    : new HttpResponseMessage(HttpStatusCode.Unauthorized);
            }

            if (uri.Contains("tags/list") && req.Headers.Authorization == null)
            {
                return BearerChallenge();
            }

            if (uri.Contains("tags/list") && req.Headers.Authorization?.Parameter == "fake-oci-token")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { tags = new[] { "2.0.0" } }), Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var service = new HelmUpdateService(new FakeHttpClientFactory(handler), new MemoryCache(new MemoryCacheOptions()), NullLogger<HelmUpdateService>.Instance);

        var releases = new[]
        {
            new HelmReleaseSummaryDto("rr", "apps", 1, DateTimeOffset.UtcNow, "deployed",
                "resilience-reset-1.2.0", "resilience-reset", "1.2.0", "1.2.0")
        };
        var hints = new Dictionary<string, string> { ["apps/rr"] = OciRepoUrl };
        var authContexts = new Dictionary<string, HelmRegistryAuthContext>
        {
            ["apps/rr"] = new HelmRegistryAuthContext("creds:batchuser:q1", "batchuser", "batchtoken")
        };

        var results = await service.CheckReleasesAsync(releases, hints, authContexts, false, default);

        Assert.True(results["apps/rr"].IsOutdated);
        Assert.Equal("2.0.0", results["apps/rr"].LatestVersion);
        Assert.Equal(BasicHeader("batchuser", "batchtoken"), capturedTokenAuth);
    }
}
