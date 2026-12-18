using System.Net;
using System.Text;
using ControlPlane.Api.Features.Adapters.Kubernetes;
using ControlPlane.Api.Features.Agents;
using ControlPlane.Api.Features.Agents.Models;
using ControlPlane.Api.Features.Orchestration;
using ControlPlane.Api.Features.Orchestration.Temporal;
using ControlPlane.Api.Features.Orchestration.Temporal.Activities;
using ControlPlane.Api.Features.Orchestration.Temporal.Activities.Models;
using ControlPlane.Api.Hubs;
using ControlPlane.Api.Storage;
using ControlPlane.Api.Storage.Entities;
using k8s;
using k8s.Autorest;
using k8s.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using HostEntity = ControlPlane.Api.Storage.Entities.Host;

namespace ControlPlane.Api.Tests;

public class KubernetesAdapterTests
{
    private class MockDelegatingHandler : DelegatingHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;

        public MockDelegatingHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        {
            _handler = handler;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = _handler(request);
            response.RequestMessage ??= request;
            return Task.FromResult(response);
        }
    }

    private static (IKubernetes Client, List<HttpRequestMessage> Requests) CreateMockK8s(Func<HttpRequestMessage, HttpResponseMessage> responseFactory)
    {
        var requests = new List<HttpRequestMessage>();
        var delegatingHandler = new MockDelegatingHandler(req =>
        {
            requests.Add(req);
            return responseFactory(req);
        });

        var config = new KubernetesClientConfiguration { Host = "http://localhost:8080" };
        var client = new Kubernetes(config, delegatingHandler);
        return (client, requests);
    }

    [Fact]
    public async Task CordonNodeAsync_PatchesNode_ToUnschedulableTrue()
    {
        string? patchBody = null;
        var (client, requests) = CreateMockK8s(req =>
        {
            Console.WriteLine($"[TEST INTERCEPT] {req.Method} {req.RequestUri}");
            if (req.RequestUri!.ToString().Contains("/api/v1/nodes/k8s-worker-01"))
            {
                patchBody = req.Content?.ReadAsStringAsync().Result;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"metadata\":{\"name\":\"k8s-worker-01\"},\"spec\":{\"unschedulable\":true}}", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var loggerFactory = LoggerFactory.Create(b => b.AddConsole());
        var adapter = new KubernetesAdapter(client, loggerFactory.CreateLogger<KubernetesAdapter>());
        var result = await adapter.CordonNodeAsync("k8s-worker-01");

        if (!result)
        {
            foreach (var r in requests)
            {
                Console.WriteLine($"Intercepted request: {r.Method} {r.RequestUri}");
            }
        }

        Assert.True(result);
        Assert.NotNull(patchBody);
        Assert.Contains("\"unschedulable\": true", patchBody);
    }

    [Fact]
    public async Task UncordonNodeAsync_PatchesNode_ToUnschedulableFalse()
    {
        string? patchBody = null;
        var (client, requests) = CreateMockK8s(req =>
        {
            if (req.Method.Method == "PATCH" && req.RequestUri!.ToString().Contains("/api/v1/nodes/k8s-worker-01"))
            {
                patchBody = req.Content!.ReadAsStringAsync().Result;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"metadata\":{\"name\":\"k8s-worker-01\"},\"spec\":{\"unschedulable\":false}}", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var result = await adapter.UncordonNodeAsync("k8s-worker-01");

        Assert.True(result);
        Assert.NotNull(patchBody);
        Assert.Contains("\"unschedulable\": false", patchBody);
    }

    [Fact]
    public async Task DrainNodeAsync_EvictsNonDaemonSetPods_AndFiltersMirrorPods()
    {
        var podListJson = """
        {
            "items": [
                {
                    "metadata": {
                        "name": "web-api-pod-1",
                        "namespace": "default"
                    },
                    "spec": { "nodeName": "k8s-worker-01" },
                    "status": { "phase": "Running" }
                },
                {
                    "metadata": {
                        "name": "node-exporter-ds-1",
                        "namespace": "monitoring",
                        "ownerReferences": [
                            { "kind": "DaemonSet", "name": "node-exporter" }
                        ]
                    },
                    "spec": { "nodeName": "k8s-worker-01" },
                    "status": { "phase": "Running" }
                },
                {
                    "metadata": {
                        "name": "kube-proxy-mirror",
                        "namespace": "kube-system",
                        "annotations": {
                            "kubernetes.io/config.mirror": "abc1234"
                        }
                    },
                    "spec": { "nodeName": "k8s-worker-01" },
                    "status": { "phase": "Running" }
                },
                {
                    "metadata": {
                        "name": "completed-job-pod",
                        "namespace": "default"
                    },
                    "spec": { "nodeName": "k8s-worker-01" },
                    "status": { "phase": "Succeeded" }
                }
            ]
        }
        """;

        var emptyPodListJson = """{ "items": [] }""";
        var evictionRequests = new List<string>();
        var listCallCount = 0;

        var (client, requests) = CreateMockK8s(req =>
        {
            var uri = req.RequestUri!.ToString();

            // Patch cordon
            if (req.Method.Method == "PATCH")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
            }

            // Pod listing
            if (req.Method == HttpMethod.Get && uri.Contains("/api/v1/pods"))
            {
                listCallCount++;
                var responseContent = listCallCount == 1 ? podListJson : emptyPodListJson;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(responseContent, Encoding.UTF8, "application/json")
                };
            }

            // Pod eviction
            if (req.Method == HttpMethod.Post && uri.Contains("/eviction"))
            {
                evictionRequests.Add(uri);
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var result = await adapter.DrainNodeAsync("k8s-worker-01", TimeSpan.FromSeconds(5));

        Assert.True(result.Success);
        Assert.Equal(1, result.EvictedPodCount);
        Assert.Single(evictionRequests);
        Assert.Contains("/namespaces/default/pods/web-api-pod-1/eviction", evictionRequests[0]);
    }

    [Fact]
    public async Task DrainNodeAsync_RetriesOnHttp429_WhenPdbConflictOccurs()
    {
        var podListJson = """
        {
            "items": [
                {
                    "metadata": {
                        "name": "pdb-protected-pod",
                        "namespace": "production"
                    },
                    "spec": { "nodeName": "k8s-worker-02" },
                    "status": { "phase": "Running" }
                }
            ]
        }
        """;

        var emptyPodListJson = """{ "items": [] }""";
        var evictionAttempts = 0;
        var listCallCount = 0;

        var (client, _) = CreateMockK8s(req =>
        {
            var uri = req.RequestUri!.ToString();

            if (req.Method.Method == "PATCH")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get && uri.Contains("/api/v1/pods"))
            {
                listCallCount++;
                var responseContent = listCallCount == 1 ? podListJson : emptyPodListJson;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(responseContent, Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Post && uri.Contains("/eviction"))
            {
                evictionAttempts++;
                if (evictionAttempts == 1)
                {
                    // First attempt: PDB violation 429 Too Many Requests
                    return new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                    {
                        Content = new StringContent("{\"message\":\"Cannot evict pod as it would violate pod disruption budget\"}", Encoding.UTF8, "application/json")
                    };
                }

                // Second attempt: Success
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var result = await adapter.DrainNodeAsync("k8s-worker-02", TimeSpan.FromSeconds(5));

        Assert.True(result.Success);
        Assert.Equal(1, result.EvictedPodCount);
        Assert.True(evictionAttempts >= 2);
    }

    [Fact]
    public async Task DrainNodeAsync_IgnoresLonghornInstanceManagerPods()
    {
        var podListJson = """
        {
            "items": [
                {
                    "metadata": {
                        "name": "instance-manager-9d58420e8bd90c1998c578e53322d833",
                        "namespace": "longhorn-system"
                    },
                    "spec": { "nodeName": "k8s-worker-01" },
                    "status": { "phase": "Running" }
                },
                {
                    "metadata": {
                        "name": "minio-pool-0-0",
                        "namespace": "minio-tenant"
                    },
                    "spec": { "nodeName": "k8s-worker-01" },
                    "status": { "phase": "Running" }
                }
            ]
        }
        """;

        var emptyPodListJson = """{ "items": [] }""";
        var evictionRequests = new List<string>();
        var listCallCount = 0;

        var (client, _) = CreateMockK8s(req =>
        {
            var uri = req.RequestUri!.ToString();

            if (req.Method.Method == "PATCH")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get && uri.Contains("/api/v1/pods"))
            {
                listCallCount++;
                var responseContent = listCallCount == 1 ? podListJson : emptyPodListJson;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(responseContent, Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Post && uri.Contains("/eviction"))
            {
                evictionRequests.Add(uri);
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var result = await adapter.DrainNodeAsync("k8s-worker-01", TimeSpan.FromSeconds(5));

        Assert.True(result.Success);
        Assert.Equal(1, result.EvictedPodCount);
        Assert.Single(evictionRequests);
        Assert.Contains("minio-pool-0-0", evictionRequests[0]);
        Assert.DoesNotContain("instance-manager", evictionRequests[0]);
    }

    [Fact]
    public async Task KubernetesCordonStep_Rollback_UncordonsNode()
    {
        var isCordoned = false;

        var (client, _) = CreateMockK8s(req =>
        {
            var uri = req.RequestUri!.ToString();
            if (req.Method == HttpMethod.Get && uri.Contains("/api/v1/nodes/k8s-worker-01"))
            {
                var nodeJson = """
                {
                    "metadata": { "name": "k8s-worker-01" },
                    "spec": { "unschedulable": false },
                    "status": {
                        "conditions": [{ "type": "Ready", "status": "True" }]
                    }
                }
                """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(nodeJson, Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get && uri.Contains("/api/v1/pods"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"items\":[]}", Encoding.UTF8, "application/json")
                };
            }

            if (req.Method.Method == "PATCH" && uri.Contains("/api/v1/nodes/k8s-worker-01"))
            {
                var body = req.Content!.ReadAsStringAsync().Result;
                isCordoned = body.Contains("\"unschedulable\": true");
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);

        var host = new HostEntity
        {
            Id = Guid.NewGuid(),
            Hostname = "k8s-worker-01",
            IpAddress = "192.168.1.105",
            OsFamily = "linux_debian",
            TargetType = "baremetal"
        };

        var job = new UpdateJob
        {
            Id = Guid.NewGuid(),
            TargetHostId = host.Id,
            InitiatedBy = "Tester",
            Status = "Running"
        };

        var mockHub = new MockHubContext();
        var mockCmd = new MockCommandExecutor();
        var connManager = new AgentConnectionManager(NullLogger<AgentConnectionManager>.Instance);

        var context = new JobExecutionContext(
            job,
            host,
            scopeFactory: null!,
            hubContext: mockHub,
            commandExecutor: mockCmd,
            connectionManager: connManager,
            logger: NullLogger.Instance
        );

        var cordonStep = new KubernetesCordonStep(adapter);

        // 1. Execute cordon
        var execResult = await cordonStep.ExecuteAsync(context, CancellationToken.None);
        Assert.True(execResult.Success);
        Assert.True(isCordoned);

        // 2. Rollback uncordons
        await cordonStep.RollbackAsync(context, CancellationToken.None);
        Assert.False(isCordoned);
    }

    [Fact]
    public async Task ApplyManifestYamlAsync_AppliesSecretAndConfigMap()
    {
        var (client, requests) = CreateMockK8s(req =>
        {
            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var yaml = @"
apiVersion: v1
kind: Secret
metadata:
  name: my-secret
  namespace: test-ns
stringData:
  PASSWORD: password123
---
apiVersion: v1
kind: ConfigMap
metadata:
  name: my-config
  namespace: test-ns
data:
  APP_ENV: dev
";

        var result = await adapter.ApplyManifestYamlAsync(yaml, false, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains(result.AffectedResources, r => r.Contains("Secret/my-secret"));
        Assert.Contains(result.AffectedResources, r => r.Contains("ConfigMap/my-config"));
        Assert.Contains(requests, r => r.RequestUri?.AbsolutePath.Contains("/api/v1/namespaces/test-ns/secrets") == true);
        Assert.Contains(requests, r => r.RequestUri?.AbsolutePath.Contains("/api/v1/namespaces/test-ns/configmaps") == true);
    }

    [Fact]
    public async Task ApplyManifestYamlAsync_AppliesExistingService_WhenConflict()
    {
        var (client, requests) = CreateMockK8s(req =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.Contains("/services"))
            {
                return new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent("{\"kind\":\"Status\",\"status\":\"Failure\",\"message\":\"services already exists\",\"reason\":\"AlreadyExists\",\"code\":409}", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"metadata\":{\"name\":\"my-svc\"}}", Encoding.UTF8, "application/json")
            };
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var yaml = @"
apiVersion: v1
kind: Service
metadata:
  name: my-svc
  namespace: test-ns
spec:
  ports:
  - port: 80
";

        var result = await adapter.ApplyManifestYamlAsync(yaml, false, CancellationToken.None);
        Assert.True(result.Success, result.Message);
        Assert.Contains(result.AffectedResources, r => r.Contains("Service/my-svc (patched)") || r.Contains("Service/my-svc (updated)"));
    }

    [Fact]
    public async Task ApplyManifestYamlAsync_AppliesExistingDeployment_WithStaleResourceVersionAndStatus()
    {
        var (client, requests) = CreateMockK8s(req =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.Contains("/deployments"))
            {
                return new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent("{\"kind\":\"Status\",\"status\":\"Failure\",\"message\":\"deployments already exists\",\"reason\":\"AlreadyExists\",\"code\":409}", Encoding.UTF8, "application/json")
                };
            }
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.Contains("/deployments/my-deployment"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"metadata\":{\"name\":\"my-deployment\",\"resourceVersion\":\"current-rv-12345\"}}", Encoding.UTF8, "application/json")
                };
            }
            if (req.Method == HttpMethod.Put && req.RequestUri!.AbsolutePath.Contains("/deployments/my-deployment"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"metadata\":{\"name\":\"my-deployment\",\"resourceVersion\":\"current-rv-12345\"}}", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var yaml = @"
apiVersion: apps/v1
kind: Deployment
metadata:
  labels:
    app.kubernetes.io/name: web-app
  name: my-deployment
  namespace: prod
  resourceVersion: 'stale-rv-999'
spec:
  replicas: 3
  template:
    spec:
      containers:
      - name: nginx
        image: nginx:latest
status:
  availableReplicas: 2
";

        var result = await adapter.ApplyManifestYamlAsync(yaml, false, CancellationToken.None);
        Assert.True(result.Success, result.Message);
        Assert.Contains(result.AffectedResources, r => r.Contains("Deployment/my-deployment (updated)"));

        var putRequest = requests.FirstOrDefault(r => r.Method == HttpMethod.Put && r.RequestUri!.AbsolutePath.Contains("/deployments/my-deployment"));
        Assert.NotNull(putRequest);
    }

    [Fact]
    public async Task ApplyManifestYamlAsync_AppliesExistingService_WithStaleResourceVersionAndStatusAndPreservesClusterIP()
    {
        var (client, requests) = CreateMockK8s(req =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.Contains("/services"))
            {
                return new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent("{\"kind\":\"Status\",\"status\":\"Failure\",\"message\":\"services already exists\",\"reason\":\"AlreadyExists\",\"code\":409}", Encoding.UTF8, "application/json")
                };
            }
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.Contains("/services/my-api-svc"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"metadata\":{\"name\":\"my-api-svc\",\"resourceVersion\":\"current-rv-555\"},\"spec\":{\"clusterIP\":\"10.43.0.100\",\"clusterIPs\":[\"10.43.0.100\"]}}", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"metadata\":{\"name\":\"my-api-svc\"}}", Encoding.UTF8, "application/json")
            };
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var yaml = @"
apiVersion: v1
kind: Service
metadata:
  labels:
    app.kubernetes.io/name: api
  name: my-api-svc
  namespace: prod
  resourceVersion: 'stale-rv-111'
spec:
  ports:
  - port: 8080
    targetPort: 8080
status:
  loadBalancer: {}
";

        var result = await adapter.ApplyManifestYamlAsync(yaml, false, CancellationToken.None);
        Assert.True(result.Success, result.Message);
        Assert.Contains(result.AffectedResources, r => r.Contains("Service/my-api-svc"));
    }

    [Fact]
    public async Task ApplyManifestYamlAsync_AppliesCustomResource_WhenConflict()
    {
        var crdListJson = @"{
            ""items"": [
                {
                    ""spec"": {
                        ""group"": ""redis.redis.opstreelabs.in"",
                        ""names"": {
                            ""kind"": ""Redis"",
                            ""plural"": ""redis"",
                            ""singular"": ""redis""
                        },
                        ""scope"": ""Namespaced"",
                        ""versions"": [
                            { ""name"": ""v1beta2"", ""served"": true, ""storage"": true }
                        ]
                    }
                }
            ]
        }";

        var requests = new List<HttpRequestMessage>();
        var (client, reqs) = CreateMockK8s(req =>
        {
            requests.Add(req);
            if (req.RequestUri!.AbsolutePath.Contains("/customresourcedefinitions"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(crdListJson, Encoding.UTF8, "application/json")
                };
            }
            if (req.Method == HttpMethod.Post && req.RequestUri.AbsolutePath.Contains("/redis"))
            {
                return new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent("{\"kind\":\"Status\",\"status\":\"Failure\",\"message\":\"already exists\",\"code\":409}", Encoding.UTF8, "application/json")
                };
            }
            if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath.Contains("/redis/my-redis"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"metadata\":{\"name\":\"my-redis\",\"resourceVersion\":\"999\"}}", Encoding.UTF8, "application/json")
                };
            }
            if (req.Method == HttpMethod.Put && req.RequestUri.AbsolutePath.Contains("/redis/my-redis"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"metadata\":{\"name\":\"my-redis\"}}", Encoding.UTF8, "application/json")
                };
            }
            if (req.Method.Method == "PATCH" && req.RequestUri.AbsolutePath.Contains("/redis/my-redis"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"metadata\":{\"name\":\"my-redis\"}}", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var yaml = @"
apiVersion: redis.redis.opstreelabs.in/v1beta2
kind: Redis
metadata:
  name: my-redis
  namespace: test-ns
spec:
  kubernetesConfig:
    image: redis:7.0.12
";

        var result = await adapter.ApplyManifestYamlAsync(yaml, false, CancellationToken.None);
        Assert.True(result.Success, result.Message + " Warnings: " + string.Join(", ", result.Warnings ?? new()));
        Assert.Contains(result.AffectedResources, r => r.Contains("Redis/my-redis"));
    }

    [Fact]
    public async Task ApplyManifestYamlAsync_FailsWithCleanMessage_WhenNoResourcesMatched()
    {
        var crdListJson = "{\"items\": []}";
        var (client, _) = CreateMockK8s(req =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("/customresourcedefinitions"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(crdListJson, Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var yaml = @"
apiVersion: nonexisting.io/v1
kind: UnknownKind
metadata:
  name: test-resource
";

        var result = await adapter.ApplyManifestYamlAsync(yaml, false, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Empty(result.AffectedResources);
        Assert.Contains("Apply failed: 0 resource(s) processed", result.Message);
        Assert.Contains(result.Warnings!, w => w.Contains("UnknownKind"));
    }

    [Fact]
    public async Task ApplyManifestYamlAsync_AppliesCustomResource_FallbackToReplaceWithInjectedRv_WhenPatchFails()
    {
        var crdListJson = @"{
            ""items"": [
                {
                    ""spec"": {
                        ""group"": ""redis.redis.opstreelabs.in"",
                        ""names"": {
                            ""kind"": ""Redis"",
                            ""plural"": ""redis"",
                            ""singular"": ""redis""
                        },
                        ""scope"": ""Namespaced"",
                        ""versions"": [
                            { ""name"": ""v1beta2"", ""served"": true, ""storage"": true }
                        ]
                    }
                }
            ]
        }";

        string? putBody = null;
        var (client, reqs) = CreateMockK8s(req =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("/customresourcedefinitions"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(crdListJson, Encoding.UTF8, "application/json")
                };
            }
            if (req.Method == HttpMethod.Post && req.RequestUri.AbsolutePath.Contains("/redis"))
            {
                return new HttpResponseMessage(HttpStatusCode.Conflict)
                {
                    Content = new StringContent("{\"kind\":\"Status\",\"status\":\"Failure\",\"message\":\"already exists\",\"code\":409}", Encoding.UTF8, "application/json")
                };
            }
            if (req.Method == HttpMethod.Get && req.RequestUri.AbsolutePath.Contains("/redis/my-redis"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"metadata\":{\"name\":\"my-redis\",\"resourceVersion\":\"rv-555\"}}", Encoding.UTF8, "application/json")
                };
            }
            if (req.Method.Method == "PATCH")
            {
                // Simulate patch rejected, forcing fallback to Replace
                return new HttpResponseMessage(HttpStatusCode.UnsupportedMediaType);
            }
            if (req.Method == HttpMethod.Put && req.RequestUri.AbsolutePath.Contains("/redis/my-redis"))
            {
                putBody = req.Content?.ReadAsStringAsync().Result;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"metadata\":{\"name\":\"my-redis\"}}", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var yaml = @"
apiVersion: redis.redis.opstreelabs.in/v1beta2
kind: Redis
metadata:
  name: my-redis
  namespace: test-ns
spec:
  kubernetesConfig:
    image: redis:7.0.12
status:
  phase: Running
";

        var result = await adapter.ApplyManifestYamlAsync(yaml, false, CancellationToken.None);
        Assert.True(result.Success, result.Message);
        Assert.Contains("Redis/my-redis (updated)", result.AffectedResources);
        Assert.NotNull(putBody);
        Assert.Contains("\"resourceVersion\":\"rv-555\"", putBody);
        Assert.DoesNotContain("\"status\"", putBody);
    }

    [Fact]
    public async Task GetResourceYamlAsync_CleansCustomResourceMetadataAndStatus()
    {
        var crdListJson = @"{
            ""items"": [
                {
                    ""spec"": {
                        ""group"": ""redis.redis.opstreelabs.in"",
                        ""names"": {
                            ""kind"": ""Redis"",
                            ""plural"": ""redis"",
                            ""singular"": ""redis""
                        },
                        ""scope"": ""Namespaced"",
                        ""versions"": [
                            { ""name"": ""v1beta2"", ""served"": true }
                        ]
                    }
                }
            ]
        }";

        var (client, _) = CreateMockK8s(req =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("/customresourcedefinitions"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(crdListJson, Encoding.UTF8, "application/json")
                };
            }
            if (req.RequestUri.AbsolutePath.Contains("/redis/my-redis"))
            {
                var json = @"{
                    ""apiVersion"": ""redis.redis.opstreelabs.in/v1beta2"",
                    ""kind"": ""Redis"",
                    ""metadata"": {
                        ""name"": ""my-redis"",
                        ""namespace"": ""test-ns"",
                        ""resourceVersion"": ""999"",
                        ""uid"": ""uuid-123"",
                        ""generation"": 1,
                        ""creationTimestamp"": ""2026-01-01T00:00:00Z"",
                        ""managedFields"": [{""manager"": ""test""}]
                    },
                    ""spec"": {
                        ""kubernetesConfig"": { ""image"": ""redis:7.0.12"" }
                    },
                    ""status"": {
                        ""phase"": ""Running""
                    }
                }";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var logger = LoggerFactory.Create(b => b.AddConsole().SetMinimumLevel(LogLevel.Debug)).CreateLogger<KubernetesAdapter>();
        var adapter = new KubernetesAdapter(client, logger);
        var yaml = await adapter.GetResourceYamlAsync("test-ns", "my-redis", "Redis", CancellationToken.None);

        Assert.NotNull(yaml);
        Assert.Contains("name: my-redis", yaml);
        Assert.DoesNotContain("managedFields", yaml);
        Assert.DoesNotContain("resourceVersion", yaml);
        Assert.DoesNotContain("creationTimestamp", yaml);
        Assert.DoesNotContain("status:", yaml);
    }

    [Fact]
    public async Task GetServiceAsync_ReturnsServiceDetailWithCleanRawYaml()
    {
        var (client, requests) = CreateMockK8s(req =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("/endpoints/web-svc"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"subsets\":[{\"addresses\":[{\"ip\":\"10.244.0.5\"},{\"ip\":\"10.244.0.6\"}]}]}", Encoding.UTF8, "application/json")
                };
            }
            if (req.RequestUri!.AbsolutePath.Contains("/services/web-svc"))
            {
                var json = @"{
                    ""metadata"": {
                        ""name"": ""web-svc"",
                        ""namespace"": ""prod"",
                        ""resourceVersion"": ""12345"",
                        ""uid"": ""some-uid-abc"",
                        ""generation"": 1,
                        ""creationTimestamp"": ""2026-01-01T00:00:00Z"",
                        ""managedFields"": [{""manager"": ""k8s""}]
                    },
                    ""spec"": {
                        ""type"": ""ClusterIP"",
                        ""clusterIP"": ""10.43.0.50"",
                        ""clusterIPs"": [""10.43.0.50""],
                        ""ports"": [{""name"": ""http"", ""port"": 80, ""targetPort"": 8080, ""protocol"": ""TCP""}],
                        ""selector"": {""app"": ""web""}
                    },
                    ""status"": {
                        ""loadBalancer"": {}
                    }
                }";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var detail = await adapter.GetServiceAsync("prod", "web-svc", CancellationToken.None);

        Assert.NotNull(detail);
        Assert.Equal("web-svc", detail.Name);
        Assert.Equal("prod", detail.Namespace);
        Assert.Equal("10.43.0.50", detail.ClusterIp);
        Assert.Equal(2, detail.EndpointsCount);
        Assert.NotNull(detail.RawYaml);
        Assert.DoesNotContain("resourceVersion", detail.RawYaml);
        Assert.DoesNotContain("uid", detail.RawYaml);
        Assert.DoesNotContain("managedFields", detail.RawYaml);
        Assert.DoesNotContain("status:", detail.RawYaml);
    }

    [Fact]
    public async Task UpdateServiceAsync_UpdatesServiceSuccessfully()
    {
        var (client, requests) = CreateMockK8s(req =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.Contains("/services/web-svc"))
            {
                var json = @"{
                    ""metadata"": {""name"": ""web-svc"", ""namespace"": ""prod"", ""resourceVersion"": ""100""},
                    ""spec"": {""type"": ""ClusterIP"", ""clusterIP"": ""10.43.0.50""}
                }";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }
            if (req.Method == HttpMethod.Put && req.RequestUri!.AbsolutePath.Contains("/services/web-svc"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"metadata\":{\"name\":\"web-svc\"}}", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var reqDto = new K8sUpdateServiceRequestDto(
            Type: "NodePort",
            Ports: new List<K8sServicePortDto> { new("http", 80, "8080", "TCP", 30080) }
        );

        var result = await adapter.UpdateServiceAsync("prod", "web-svc", reqDto, CancellationToken.None);
        Assert.True(result.Success, result.Message);
        Assert.Contains(requests, r => r.Method == HttpMethod.Put && r.RequestUri!.AbsolutePath.Contains("/services/web-svc"));
    }

    [Fact]
    public async Task ListServicesAsync_ReturnsServicesWithEndpointsAndPorts()
    {
        var (client, requests) = CreateMockK8s(req =>
        {
            if (req.RequestUri!.AbsolutePath.Contains("/services"))
            {
                var json = @"{
                    ""items"": [
                        {
                            ""metadata"": { ""name"": ""web-svc"", ""namespace"": ""prod"", ""creationTimestamp"": ""2026-01-01T00:00:00Z"" },
                            ""spec"": {
                                ""type"": ""LoadBalancer"",
                                ""clusterIP"": ""10.43.10.20"",
                                ""externalIPs"": [""192.168.1.50""],
                                ""selector"": { ""app"": ""web"" },
                                ""ports"": [
                                    { ""name"": ""http"", ""port"": 80, ""targetPort"": 8080, ""protocol"": ""TCP"", ""nodePort"": 30080 }
                                ]
                            },
                            ""status"": {
                                ""loadBalancer"": {
                                    ""ingress"": [ { ""ip"": ""192.168.1.50"" } ]
                                }
                            }
                        }
                    ]
                }";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }
            if (req.RequestUri.AbsolutePath.Contains("/endpoints"))
            {
                var json = @"{
                    ""items"": [
                        {
                            ""metadata"": { ""name"": ""web-svc"", ""namespace"": ""prod"" },
                            ""subsets"": [
                                { ""addresses"": [ { ""ip"": ""10.42.0.1"" }, { ""ip"": ""10.42.0.2"" } ] }
                            ]
                        }
                    ]
                }";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var services = await adapter.ListServicesAsync("prod", CancellationToken.None);

        Assert.Single(services);
        var svc = services[0];
        Assert.Equal("web-svc", svc.Name);
        Assert.Equal("prod", svc.Namespace);
        Assert.Equal("LoadBalancer", svc.Type);
        Assert.Equal("10.43.10.20", svc.ClusterIp);
        Assert.Contains("192.168.1.50", svc.ExternalIps!);
        Assert.Equal(2, svc.EndpointsCount);
        Assert.Single(svc.Ports);
        Assert.Equal(80, svc.Ports[0].Port);
        Assert.Equal("8080", svc.Ports[0].TargetPort);
        Assert.Equal(30080, svc.Ports[0].NodePort);
        Assert.Equal("web", svc.Selector!["app"]);
    }

    [Fact]
    public async Task CreateSecretAsync_WithInvalidName_FailsValidation()
    {
        var (client, _) = CreateMockK8s(req => new HttpResponseMessage(HttpStatusCode.OK));
        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);

        var req = new K8sCreateSecretRequestDto("INVALID_UPPERCASE", "default", "Opaque");
        var result = await adapter.CreateSecretAsync("default", req, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("invalid", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("lowercase", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CreateSecretAsync_ValidRequest_CreatesSecretSuccessfully()
    {
        var (client, requests) = CreateMockK8s(req =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath.Contains("/secrets"))
            {
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("{\"metadata\":{\"name\":\"valid-secret\"}}", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            };
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var req = new K8sCreateSecretRequestDto("valid-secret", "default", "Opaque", new Dictionary<string, string> { ["password"] = "secret123" });
        var result = await adapter.CreateSecretAsync("default", req, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains(requests, r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.Contains("/namespaces/default/secrets"));
    }

    [Fact]
    public async Task GetAppBundleAsync_WithSecretAndConfigMapAndLiteralEnvVars_ParsesCorrectly()
    {
        var deploymentJson = """
        {
            "metadata": {
                "name": "my-app",
                "namespace": "default"
            },
            "spec": {
                "replicas": 2,
                "template": {
                    "spec": {
                        "containers": [
                            {
                                "name": "web",
                                "image": "nginx:latest",
                                "ports": [{ "name": "http", "containerPort": 80, "protocol": "TCP" }],
                                "env": [
                                    { "name": "PORT", "value": "8080" },
                                    {
                                        "name": "DB_PASS",
                                        "valueFrom": {
                                            "secretKeyRef": {
                                                "name": "db-secret",
                                                "key": "password"
                                            }
                                        }
                                    },
                                    {
                                        "name": "APP_ENV",
                                        "valueFrom": {
                                            "configMapKeyRef": {
                                                "name": "app-config",
                                                "key": "env"
                                            }
                                        }
                                    }
                                ],
                                "envFrom": [
                                    {
                                        "secretRef": { "name": "app-secrets" },
                                        "prefix": "SEC_"
                                    },
                                    {
                                        "configMapRef": { "name": "shared-config" }
                                    }
                                ]
                            }
                        ]
                    }
                }
            }
        }
        """;

        var (client, _) = CreateMockK8s(req =>
        {
            var uri = req.RequestUri!.ToString();
            if (req.Method == HttpMethod.Get && uri.Contains("/apis/apps/v1/namespaces/default/deployments/my-app"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(deploymentJson, Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var bundle = await adapter.GetAppBundleAsync("default", "my-app", CancellationToken.None);

        Assert.NotNull(bundle);
        Assert.Equal("my-app", bundle.Name);
        Assert.Equal("Deployment", bundle.Kind);
        Assert.Equal(2, bundle.Replicas);
        Assert.Equal(3, bundle.EnvironmentVariables.Count);

        var portVar = bundle.EnvironmentVariables.First(e => e.Key == "PORT");
        Assert.Equal("8080", portVar.Value);
        Assert.False(portVar.IsSecret);
        Assert.Null(portVar.SecretName);
        Assert.Equal("web", portVar.ContainerName);

        var dbPassVar = bundle.EnvironmentVariables.First(e => e.Key == "DB_PASS");
        Assert.True(dbPassVar.IsSecret);
        Assert.Equal("db-secret", dbPassVar.SecretName);
        Assert.Equal("password", dbPassVar.SecretKey);
        Assert.Equal("web", dbPassVar.ContainerName);

        var appEnvVar = bundle.EnvironmentVariables.First(e => e.Key == "APP_ENV");
        Assert.False(appEnvVar.IsSecret);
        Assert.Equal("app-config", appEnvVar.ConfigMapName);
        Assert.Equal("env", appEnvVar.ConfigMapKey);
        Assert.Equal("web", appEnvVar.ContainerName);

        Assert.NotNull(bundle.EnvFrom);
        Assert.Equal(2, bundle.EnvFrom.Count);
        Assert.Equal("app-secrets", bundle.EnvFrom[0].SecretRef);
        Assert.Equal("SEC_", bundle.EnvFrom[0].Prefix);
        Assert.Equal("shared-config", bundle.EnvFrom[1].ConfigMapRef);
    }

    [Fact]
    public async Task GetAppBundleAsync_ForDaemonSet_ReturnsDaemonSetKind()
    {
        var daemonSetJson = """
        {
            "metadata": {
                "name": "node-exporter",
                "namespace": "monitoring"
            },
            "spec": {
                "template": {
                    "spec": {
                        "containers": [
                            {
                                "name": "exporter",
                                "image": "prom/node-exporter:latest",
                                "env": [
                                    { "name": "NODE_NAME", "value": "node-1" }
                                ]
                            }
                        ]
                    }
                }
            },
            "status": {
                "desiredNumberScheduled": 3
            }
        }
        """;

        var (client, _) = CreateMockK8s(req =>
        {
            var uri = req.RequestUri!.ToString();
            if (req.Method == HttpMethod.Get && uri.Contains("/apis/apps/v1/namespaces/monitoring/daemonsets/node-exporter"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(daemonSetJson, Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var bundle = await adapter.GetAppBundleAsync("monitoring", "node-exporter", CancellationToken.None);

        Assert.NotNull(bundle);
        Assert.Equal("node-exporter", bundle.Name);
        Assert.Equal("DaemonSet", bundle.Kind);
        Assert.Equal(3, bundle.Replicas);
        Assert.Single(bundle.EnvironmentVariables);
        Assert.Equal("NODE_NAME", bundle.EnvironmentVariables[0].Key);
        Assert.Equal("node-1", bundle.EnvironmentVariables[0].Value);
    }

    private class MockHubContext : IHubContext<JobLogHub, IJobClient>
    {
        public IHubClients<IJobClient> Clients { get; } = new MockHubClients();
        public IGroupManager Groups { get; } = null!;
    }

    private class MockHubClients : IHubClients<IJobClient>
    {
        public IJobClient All => new MockJobClient();
        public IJobClient AllExcept(IReadOnlyList<string> excludedConnectionIds) => new MockJobClient();
        public IJobClient Client(string connectionId) => new MockJobClient();
        public IJobClient Clients(IReadOnlyList<string> connectionIds) => new MockJobClient();
        public IJobClient Group(string groupName) => new MockJobClient();
        public IJobClient GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => new MockJobClient();
        public IJobClient Groups(IReadOnlyList<string> groupNames) => new MockJobClient();
        public IJobClient User(string userId) => new MockJobClient();
        public IJobClient Users(IReadOnlyList<string> userIds) => new MockJobClient();
    }

    private class MockJobClient : IJobClient
    {
        public Task ReceiveLogLine(Guid jobId, long sequenceId, string streamType, string logLine, DateTimeOffset timestamp) => Task.CompletedTask;
        public Task JobStatusChanged(Guid jobId, string status, string? activeStep) => Task.CompletedTask;
    }

    private class MockCommandExecutor : IAgentCommandExecutor
    {
        public Task<AgentCommandResult> ExecuteCommandAsync(Guid hostId, Guid jobId, string command, string[] args, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(new AgentCommandResult(true, 0, null));
        }

        public void NotifyFrame(Guid hostId, AgentFrameData frame) { }
    }

    [Fact]
    public void IsEvictable_EvictsControlPlaneApiPodsByDefault_AndIgnoresSystemDaemons()
    {
        // 1. ControlPlane API pod with standard Helm labels
        var cpPod = new V1Pod
        {
            Metadata = new V1ObjectMeta
            {
                Name = "controlplane-api-74fbd65b6-xyz",
                NamespaceProperty = "controlplane",
                Labels = new Dictionary<string, string>
                {
                    ["app.kubernetes.io/part-of"] = "controlplane",
                    ["app.kubernetes.io/component"] = "api"
                }
            },
            Status = new V1PodStatus { Phase = "Running" }
        };
        Assert.True(KubernetesAdapter.IsControlPlaneApiPod(cpPod));
        Assert.True(KubernetesAdapter.IsEvictable(cpPod, ignoreDaemonSets: true));
        Assert.False(KubernetesAdapter.IsEvictable(cpPod, ignoreDaemonSets: true, includeControlPlaneApi: false));

        // 2. ControlPlane API pod with app name prefix
        var namedCpPod = new V1Pod
        {
            Metadata = new V1ObjectMeta
            {
                Name = "controlplane-api-68f7b764c-8pl2q",
                NamespaceProperty = "default"
            },
            Status = new V1PodStatus { Phase = "Running" }
        };
        Assert.True(KubernetesAdapter.IsControlPlaneApiPod(namedCpPod));
        Assert.True(KubernetesAdapter.IsEvictable(namedCpPod, ignoreDaemonSets: true));
        Assert.False(KubernetesAdapter.IsEvictable(namedCpPod, ignoreDaemonSets: true, includeControlPlaneApi: false));

        // 3. Regular application pod should be evictable
        var appPod = new V1Pod
        {
            Metadata = new V1ObjectMeta
            {
                Name = "my-web-app-554ddb59c4-abcde",
                NamespaceProperty = "default",
                Labels = new Dictionary<string, string>
                {
                    ["app"] = "my-web-app"
                }
            },
            Status = new V1PodStatus { Phase = "Running" }
        };
        Assert.False(KubernetesAdapter.IsControlPlaneApiPod(appPod));
        Assert.True(KubernetesAdapter.IsEvictable(appPod, ignoreDaemonSets: true));

        // 4. DaemonSet, mirror, Longhorn instance-manager, and Rook OSD pods remain non-evictable
        var dsPod = new V1Pod
        {
            Metadata = new V1ObjectMeta
            {
                Name = "cilium-agent-12345",
                OwnerReferences = new List<V1OwnerReference>
                {
                    new() { Kind = "DaemonSet", Name = "cilium" }
                }
            },
            Status = new V1PodStatus { Phase = "Running" }
        };
        Assert.False(KubernetesAdapter.IsEvictable(dsPod, ignoreDaemonSets: true));

        var mirrorPod = new V1Pod
        {
            Metadata = new V1ObjectMeta
            {
                Name = "kube-apiserver-cp-01",
                NamespaceProperty = "kube-system",
                Annotations = new Dictionary<string, string> { ["kubernetes.io/config.mirror"] = "abc" }
            },
            Status = new V1PodStatus { Phase = "Running" }
        };
        Assert.False(KubernetesAdapter.IsEvictable(mirrorPod, ignoreDaemonSets: true));

        var longhornPod = new V1Pod
        {
            Metadata = new V1ObjectMeta
            {
                Name = "instance-manager-abc123",
                NamespaceProperty = "longhorn-system"
            },
            Status = new V1PodStatus { Phase = "Running" }
        };
        Assert.False(KubernetesAdapter.IsEvictable(longhornPod, ignoreDaemonSets: true));

        var rookOsdPod = new V1Pod
        {
            Metadata = new V1ObjectMeta
            {
                Name = "rook-ceph-osd-0-abc",
                NamespaceProperty = "rook-ceph"
            },
            Status = new V1PodStatus { Phase = "Running" }
        };
        Assert.False(KubernetesAdapter.IsEvictable(rookOsdPod, ignoreDaemonSets: true));
    }

    private class StubWorkflowLogEmitter : IWorkflowLogEmitter
    {
        public List<string> Logs { get; } = new();

        public Task EmitLogAsync(Guid jobId, string streamType, string logLine, CancellationToken ct = default)
        {
            Logs.Add(logLine);
            return Task.CompletedTask;
        }

        public Task UpdateJobStatusAsync(Guid jobId, string status, string? activeStep, string? failureReason = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public Task SetSnapshotIdentifierAsync(Guid jobId, string? snapshotIdentifier, CancellationToken ct = default)
            => Task.CompletedTask;
    }

    [Fact]
    public async Task LookupNodeStatusAsync_ReturnsNotFoundOnlyOn404_AndThrowsOnTransientErrors()
    {
        // 404 NotFound -> Exists = false
        var (client404, _) = CreateMockK8s(_ => new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("{\"kind\":\"Status\",\"status\":\"Failure\",\"reason\":\"NotFound\",\"code\":404}", Encoding.UTF8, "application/json")
        });
        var adapter404 = new KubernetesAdapter(client404, NullLogger<KubernetesAdapter>.Instance);
        var lookup404 = await adapter404.LookupNodeStatusAsync("missing-node");
        Assert.False(lookup404.Exists);
        Assert.Null(lookup404.Status);

        // Timeout (TaskCanceledException) -> propagates
        var (clientTimeout, _) = CreateMockK8s(_ => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"));
        var adapterTimeout = new KubernetesAdapter(clientTimeout, NullLogger<KubernetesAdapter>.Instance);
        await Assert.ThrowsAsync<TaskCanceledException>(() => adapterTimeout.LookupNodeStatusAsync("k8s-worker-01"));

        // Network error (HttpRequestException) -> propagates
        var (clientNetErr, _) = CreateMockK8s(_ => throw new HttpRequestException("Connection refused"));
        var adapterNetErr = new KubernetesAdapter(clientNetErr, NullLogger<KubernetesAdapter>.Instance);
        await Assert.ThrowsAsync<HttpRequestException>(() => adapterNetErr.LookupNodeStatusAsync("k8s-worker-01"));

        // HTTP 500 -> propagates HttpOperationException
        var (client500, _) = CreateMockK8s(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("{\"message\":\"apiserver overloaded\"}", Encoding.UTF8, "application/json")
        });
        var adapter500 = new KubernetesAdapter(client500, NullLogger<KubernetesAdapter>.Instance);
        await Assert.ThrowsAsync<HttpOperationException>(() => adapter500.LookupNodeStatusAsync("k8s-worker-01"));
    }

    [Fact]
    public async Task KubernetesActivities_CordonNodeAsync_SkipsOn404_AndThrowsOnApiTimeout()
    {
        var services = new ServiceCollection();
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var logEmitter = new StubWorkflowLogEmitter();

        // 404 NotFound -> Skipped cleanly
        var (client404, _) = CreateMockK8s(_ => new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("{\"kind\":\"Status\",\"status\":\"Failure\",\"reason\":\"NotFound\",\"code\":404}", Encoding.UTF8, "application/json")
        });
        var adapter404 = new KubernetesAdapter(client404, NullLogger<KubernetesAdapter>.Instance);
        var activities404 = new KubernetesActivities(scopeFactory, logEmitter, NullLogger<KubernetesActivities>.Instance, adapter404);

        var skipResult = await activities404.CordonNodeAsync(new KubernetesNodeInput(Guid.NewGuid(), Guid.NewGuid(), "non-k8s-host"));
        Assert.True(skipResult.Success);
        Assert.False(skipResult.Cordoned);
        Assert.Contains("Skipped", skipResult.Message);

        // API timeout -> MUST throw so Temporal retries instead of rebooting an uncordonable node!
        var (clientTimeout, _) = CreateMockK8s(_ => throw new TaskCanceledException("HttpClient.Timeout elapsed"));
        var adapterTimeout = new KubernetesAdapter(clientTimeout, NullLogger<KubernetesAdapter>.Instance);
        var activitiesTimeout = new KubernetesActivities(scopeFactory, logEmitter, NullLogger<KubernetesActivities>.Instance, adapterTimeout);

        await Assert.ThrowsAsync<TaskCanceledException>(() =>
            activitiesTimeout.CordonNodeAsync(new KubernetesNodeInput(Guid.NewGuid(), Guid.NewGuid(), "k8s-worker-01")));
    }

    [Fact]
    public void ClassifyCriticalWorkload_DetectsCriticalInfraPods_AndDerivesOwners()
    {
        var ingressPod = new V1Pod
        {
            Metadata = new V1ObjectMeta
            {
                Name = "ingress-nginx-controller-748596b9c-abcde",
                NamespaceProperty = "ingress-nginx",
                OwnerReferences = new List<V1OwnerReference>
                {
                    new() { Kind = "ReplicaSet", Name = "ingress-nginx-controller-748596b9c", Controller = true }
                }
            }
        };
        var ingressRef = KubernetesAdapter.ClassifyCriticalWorkload(ingressPod);
        Assert.NotNull(ingressRef);
        Assert.Equal("ingress-nginx", ingressRef.Namespace);
        Assert.Equal("Deployment", ingressRef.Kind);
        Assert.Equal("ingress-nginx-controller", ingressRef.Name);

        var temporalPod = new V1Pod
        {
            Metadata = new V1ObjectMeta
            {
                Name = "temporal-frontend-6f89b7c4d-xyz12",
                NamespaceProperty = "temporal",
                OwnerReferences = new List<V1OwnerReference>
                {
                    new() { Kind = "ReplicaSet", Name = "temporal-frontend-6f89b7c4d", Controller = true }
                }
            }
        };
        var temporalRef = KubernetesAdapter.ClassifyCriticalWorkload(temporalPod);
        Assert.NotNull(temporalRef);
        Assert.Equal("temporal", temporalRef.Namespace);
        Assert.Equal("Deployment", temporalRef.Kind);
        Assert.Equal("temporal-frontend", temporalRef.Name);

        var redisPod = new V1Pod
        {
            Metadata = new V1ObjectMeta
            {
                Name = "redis-ephemeral-cache-0",
                NamespaceProperty = "controlplane",
                OwnerReferences = new List<V1OwnerReference>
                {
                    new() { Kind = "StatefulSet", Name = "redis-ephemeral-cache", Controller = true }
                }
            }
        };
        var redisRef = KubernetesAdapter.ClassifyCriticalWorkload(redisPod);
        Assert.NotNull(redisRef);
        Assert.Equal("StatefulSet", redisRef.Kind);
        Assert.Equal("redis-ephemeral-cache", redisRef.Name);

        var cpApiPod = new V1Pod
        {
            Metadata = new V1ObjectMeta
            {
                Name = "controlplane-api-74fbd65b6-xyz",
                NamespaceProperty = "controlplane",
                Labels = new Dictionary<string, string>
                {
                    ["app.kubernetes.io/part-of"] = "controlplane",
                    ["app.kubernetes.io/component"] = "api"
                },
                OwnerReferences = new List<V1OwnerReference>
                {
                    new() { Kind = "ReplicaSet", Name = "controlplane-api-74fbd65b6", Controller = true }
                }
            }
        };
        var cpRef = KubernetesAdapter.ClassifyCriticalWorkload(cpApiPod);
        Assert.NotNull(cpRef);
        Assert.Equal("Deployment", cpRef.Kind);
        Assert.Equal("controlplane-api", cpRef.Name);

        var normalPod = new V1Pod
        {
            Metadata = new V1ObjectMeta
            {
                Name = "my-blog-6d7b9c-12345",
                NamespaceProperty = "default",
                Labels = new Dictionary<string, string> { ["app"] = "my-blog" }
            }
        };
        Assert.Null(KubernetesAdapter.ClassifyCriticalWorkload(normalPod));
    }

    [Fact]
    public async Task DrainNodeAsync_EvictsRegularPodsBeforeControlPlaneApiPods_AndTracksCriticalWorkloads()
    {
        var initialPodListJson = """
        {
            "items": [
                {
                    "metadata": {
                        "name": "ingress-nginx-controller-748596-abcde",
                        "namespace": "ingress-nginx",
                        "ownerReferences": [
                            { "kind": "ReplicaSet", "name": "ingress-nginx-controller-748596", "controller": true }
                        ]
                    },
                    "spec": { "nodeName": "k8s-worker-01" },
                    "status": { "phase": "Running" }
                },
                {
                    "metadata": {
                        "name": "controlplane-api-74fbd65b6-xyz",
                        "namespace": "controlplane",
                        "labels": {
                            "app.kubernetes.io/part-of": "controlplane",
                            "app.kubernetes.io/component": "api"
                        },
                        "ownerReferences": [
                            { "kind": "ReplicaSet", "name": "controlplane-api-74fbd65b6", "controller": true }
                        ]
                    },
                    "spec": { "nodeName": "k8s-worker-01" },
                    "status": { "phase": "Running" }
                }
            ]
        }
        """;

        var onlyCpPodRemainingJson = """
        {
            "items": [
                {
                    "metadata": {
                        "name": "controlplane-api-74fbd65b6-xyz",
                        "namespace": "controlplane",
                        "labels": {
                            "app.kubernetes.io/part-of": "controlplane",
                            "app.kubernetes.io/component": "api"
                        }
                    },
                    "spec": { "nodeName": "k8s-worker-01" },
                    "status": { "phase": "Running" }
                }
            ]
        }
        """;

        var emptyPodListJson = """{ "items": [] }""";
        var evictedOrder = new List<string>();
        var listCallCount = 0;

        var (client, _) = CreateMockK8s(req =>
        {
            var uri = req.RequestUri!.ToString();

            if (req.Method.Method == "PATCH")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Get && uri.Contains("/api/v1/pods"))
            {
                listCallCount++;
                // Call 1: initial list (both pods)
                // Call 2: Phase 1 poll (ingress gone, only CP API pod remains -> Phase 1 completes!)
                // Call 3+: Phase 2 poll (all gone -> Phase 2 completes!)
                var body = listCallCount == 1
                    ? initialPodListJson
                    : listCallCount == 2
                        ? onlyCpPodRemainingJson
                        : emptyPodListJson;

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            }

            if (req.Method == HttpMethod.Post && uri.Contains("/eviction"))
            {
                evictedOrder.Add(uri);
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("{}", Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var progressMessages = new List<string>();
        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var result = await adapter.DrainNodeAsync(
            "k8s-worker-01",
            TimeSpan.FromSeconds(5),
            onProgress: msg => { progressMessages.Add(msg); return Task.CompletedTask; });

        Assert.True(result.Success);
        Assert.Equal(2, result.EvictedPodCount);
        Assert.Equal(2, evictedOrder.Count);
        Assert.Contains("ingress-nginx-controller-748596-abcde", evictedOrder[0]);
        Assert.Contains("controlplane-api-74fbd65b6-xyz", evictedOrder[1]);
        Assert.Contains(progressMessages, m => m.Contains("Evicting ControlPlane API pod 'controlplane/controlplane-api-74fbd65b6-xyz' last"));

        Assert.NotNull(result.EvictedCriticalWorkloads);
        Assert.Equal(2, result.EvictedCriticalWorkloads.Count);
        Assert.Contains(result.EvictedCriticalWorkloads, w => w.Kind == "Deployment" && w.Name == "ingress-nginx-controller");
        Assert.Contains(result.EvictedCriticalWorkloads, w => w.Kind == "Deployment" && w.Name == "controlplane-api");
    }

    [Fact]
    public async Task InspectClusterTopologyAsync_DetectsControlPlaneAndCriticalWorkloads()
    {
        var nodesJson = """
        {
            "items": [
                {
                    "metadata": {
                        "name": "k8s-cp-01",
                        "labels": { "node-role.kubernetes.io/control-plane": "" }
                    },
                    "status": { "conditions": [{ "type": "Ready", "status": "True" }] }
                },
                {
                    "metadata": {
                        "name": "k8s-worker-01",
                        "labels": {}
                    },
                    "spec": { "unschedulable": true },
                    "status": { "conditions": [{ "type": "Ready", "status": "True" }] }
                }
            ]
        }
        """;

        var podsJson = """
        {
            "items": [
                {
                    "metadata": {
                        "name": "etcd-k8s-cp-01",
                        "namespace": "kube-system",
                        "annotations": { "kubernetes.io/config.mirror": "abc" }
                    },
                    "spec": { "nodeName": "k8s-cp-01" },
                    "status": { "phase": "Running" }
                },
                {
                    "metadata": {
                        "name": "temporal-frontend-6f89b7c4d-xyz12",
                        "namespace": "temporal",
                        "ownerReferences": [{ "kind": "ReplicaSet", "name": "temporal-frontend-6f89b7c4d", "controller": true }]
                    },
                    "spec": { "nodeName": "k8s-worker-01" },
                    "status": { "phase": "Running" }
                }
            ]
        }
        """;

        var (client, _) = CreateMockK8s(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/api/v1/nodes"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(nodesJson, Encoding.UTF8, "application/json") };
            if (path.EndsWith("/api/v1/pods"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(podsJson, Encoding.UTF8, "application/json") };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var topology = await adapter.InspectClusterTopologyAsync();

        Assert.Equal(2, topology.Count);
        var cp = Assert.Single(topology, n => n.NodeName == "k8s-cp-01");
        Assert.True(cp.IsControlPlane);
        Assert.True(cp.IsReady);
        Assert.Empty(cp.CriticalWorkloads);

        var worker = Assert.Single(topology, n => n.NodeName == "k8s-worker-01");
        Assert.False(worker.IsControlPlane);
        Assert.True(worker.Unschedulable);
        var critical = Assert.Single(worker.CriticalWorkloads);
        Assert.Equal("Deployment", critical.Kind);
        Assert.Equal("temporal-frontend", critical.Name);
    }

    [Fact]
    public async Task CheckCriticalWorkloadsReadyAsync_RequiresReadyPodOffDrainedNode()
    {
        var podNodeName = "k8s-worker-01"; // Initially still on drained node

        var (client, _) = CreateMockK8s(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.Contains("/apis/apps/v1/namespaces/ingress-nginx/deployments/ingress-nginx-controller"))
            {
                var depJson = """
                {
                    "metadata": { "name": "ingress-nginx-controller", "namespace": "ingress-nginx" },
                    "spec": { "replicas": 1, "selector": { "matchLabels": { "app.kubernetes.io/name": "ingress-nginx" } } },
                    "status": { "readyReplicas": 1 }
                }
                """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(depJson, Encoding.UTF8, "application/json") };
            }

            if (path.EndsWith("/api/v1/pods"))
            {
                var podsJson = $$"""
                {
                    "items": [
                        {
                            "metadata": {
                                "name": "ingress-nginx-controller-748596-new",
                                "namespace": "ingress-nginx",
                                "labels": { "app.kubernetes.io/name": "ingress-nginx" },
                                "ownerReferences": [{ "kind": "ReplicaSet", "name": "ingress-nginx-controller-748596", "controller": true }]
                            },
                            "spec": { "nodeName": "{{podNodeName}}" },
                            "status": {
                                "phase": "Running",
                                "conditions": [{ "type": "Ready", "status": "True" }]
                            }
                        }
                    ]
                }
                """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(podsJson, Encoding.UTF8, "application/json") };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var workloads = new List<K8sCriticalWorkloadRef>
        {
            new("ingress-nginx", "Deployment", "ingress-nginx-controller", "ingress-nginx-controller-748596-old")
        };

        // 1. Only Ready pod is still on excluded node -> NOT ready
        var check1 = await adapter.CheckCriticalWorkloadsReadyAsync(workloads, "k8s-worker-01");
        Assert.False(check1.AllReady);
        Assert.Single(check1.PendingWorkloads);

        // 2. Ready pod scheduled on k8s-worker-02 -> Ready!
        podNodeName = "k8s-worker-02";
        var check2 = await adapter.CheckCriticalWorkloadsReadyAsync(workloads, "k8s-worker-01");
        Assert.True(check2.AllReady);
        Assert.Single(check2.ReadyWorkloads);
        Assert.Empty(check2.PendingWorkloads);
    }

    [Fact]
    public async Task WaitForNodeReadyAsync_ReturnsTrue_WhenNodeIsReady()
    {
        var (client, requests) = CreateMockK8s(req =>
        {
            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.Contains("/api/v1/nodes/worker-01"))
            {
                var node = new V1Node
                {
                    Metadata = new V1ObjectMeta { Name = "worker-01" },
                    Status = new V1NodeStatus
                    {
                        Conditions = new List<V1NodeCondition>
                        {
                            new(status: "True", type: "Ready")
                        }
                    }
                };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(k8s.KubernetesJson.Serialize(node), Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var isReady = await adapter.WaitForNodeReadyAsync("worker-01", TimeSpan.FromSeconds(5));

        Assert.True(isReady);
    }

    [Fact]
    public async Task GetStorageOverviewAsync_UsesKubeletFilesystemUsage_AndKeepsLonghornPhysicalSizeSeparate()
    {
        const long CapacityBytes = 21474836480L;
        const long LonghornPhysicalBytes = 30515064832L;
        const long FilesystemUsedBytes = 5368709120L;

        static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

        var summaryJson = @"{
            ""node"": { ""nodeName"": ""worker-01"" },
            ""pods"": [
                {
                    ""podRef"": { ""name"": ""app-0"", ""namespace"": ""demo"" },
                    ""volume"": [
                        {
                            ""name"": ""data"",
                            ""capacityBytes"": __CAPACITY__,
                            ""availableBytes"": 16106127360,
                            ""usedBytes"": __USED__,
                            ""pvcRef"": { ""name"": ""data"", ""namespace"": ""demo"" }
                        },
                        { ""name"": ""kube-api-access-abcde"", ""capacityBytes"": 8214876160, ""usedBytes"": 12288 }
                    ]
                }
            ]
        }"
            .Replace("__CAPACITY__", CapacityBytes.ToString())
            .Replace("__USED__", FilesystemUsedBytes.ToString());

        var pvcListJson = @"{
            ""items"": [
                {
                    ""metadata"": { ""name"": ""data"", ""namespace"": ""demo"" },
                    ""spec"": { ""storageClassName"": ""longhorn"", ""volumeName"": ""pvc-abc"", ""accessModes"": [ ""ReadWriteOnce"" ] },
                    ""status"": { ""phase"": ""Bound"", ""capacity"": { ""storage"": ""20Gi"" } }
                }
            ]
        }";

        var storageClassListJson = @"{
            ""items"": [
                {
                    ""metadata"": { ""name"": ""longhorn"" },
                    ""provisioner"": ""driver.longhorn.io"",
                    ""reclaimPolicy"": ""Delete"",
                    ""volumeBindingMode"": ""Immediate""
                }
            ]
        }";

        // Longhorn's actualSize is physically stored bytes (snapshot layers + not-yet-reclaimed blocks);
        // it exceeds the claim, so treating it as usage would paint every resized volume as full.
        var longhornVolumeListJson = $@"{{
            ""items"": [
                {{
                    ""metadata"": {{ ""name"": ""pvc-abc"" }},
                    ""spec"": {{ ""size"": ""{CapacityBytes}"", ""numberOfReplicas"": 1 }},
                    ""status"": {{
                        ""state"": ""attached"",
                        ""robustness"": ""healthy"",
                        ""actualSize"": {LonghornPhysicalBytes},
                        ""kubernetesStatus"": {{ ""pvName"": ""pvc-abc"", ""pvcName"": ""data"", ""pvcNamespace"": ""demo"" }}
                    }}
                }}
            ]
        }}";

        var nodeListJson = @"{
            ""items"": [
                {
                    ""metadata"": { ""name"": ""worker-01"" },
                    ""status"": { ""conditions"": [ { ""type"": ""Ready"", ""status"": ""True"" } ] }
                }
            ]
        }";

        var (client, _) = CreateMockK8s(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.Contains("/proxy/stats/summary")) return Json(summaryJson);
            if (path.Contains("/apis/longhorn.io/v1beta2/volumes")) return Json(longhornVolumeListJson);
            if (path.EndsWith("/api/v1/nodes")) return Json(nodeListJson);
            if (path.Contains("/persistentvolumeclaims")) return Json(pvcListJson);
            if (path.Contains("/storageclasses")) return Json(storageClassListJson);
            if (path.EndsWith("/api/v1/pods")) return Json(@"{ ""items"": [] }");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var overview = await adapter.GetStorageOverviewAsync();

        Assert.True(overview.LonghornDetected);
        var pvc = Assert.Single(overview.Pvcs);
        Assert.Equal(FilesystemUsedBytes, pvc.UsedBytes);
        Assert.Equal(LonghornPhysicalBytes, pvc.LonghornPhysicalBytes);
        Assert.Equal(CapacityBytes, pvc.CapacityBytes);
        Assert.Equal("Healthy", pvc.ReplicaHealth);
    }

    [Fact]
    public async Task GetStorageOverviewAsync_LeavesUsageUnknown_WhenNoFilesystemReportIsAvailable()
    {
        static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

        var pvcListJson = @"{
            ""items"": [
                {
                    ""metadata"": { ""name"": ""cold-vol"", ""namespace"": ""archive"" },
                    ""spec"": { ""storageClassName"": ""longhorn-static"", ""volumeName"": ""pvc-cold"", ""accessModes"": [ ""ReadWriteOnce"" ] },
                    ""status"": { ""phase"": ""Bound"", ""capacity"": { ""storage"": ""10Gi"" } }
                }
            ]
        }";

        var (client, requests) = CreateMockK8s(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/api/v1/nodes")) return Json(@"{ ""items"": [] }");
            if (path.Contains("/persistentvolumeclaims")) return Json(pvcListJson);
            if (path.Contains("/storageclasses")) return Json(@"{ ""items"": [] }");
            if (path.EndsWith("/api/v1/pods")) return Json(@"{ ""items"": [] }");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var overview = await adapter.GetStorageOverviewAsync();

        var pvc = Assert.Single(overview.Pvcs);
        Assert.Null(pvc.UsedBytes);
        Assert.Null(pvc.LonghornPhysicalBytes);
        Assert.Equal(10737418240L, pvc.CapacityBytes);
        Assert.DoesNotContain(requests, r => r.RequestUri!.AbsolutePath.Contains("/proxy/stats/summary"));
    }

    [Fact]
    public async Task ListPodsAsync_JoinsPodMetricsAndContainerResources_AndHandlesMissingMetricsServer()
    {
        static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

        var podsJson = @"{
            ""items"": [
                {
                    ""metadata"": { ""name"": ""app-pod-1"", ""namespace"": ""apps"" },
                    ""spec"": {
                        ""nodeName"": ""worker-01"",
                        ""containers"": [
                            {
                                ""name"": ""app"",
                                ""resources"": {
                                    ""requests"": { ""cpu"": ""100m"", ""memory"": ""64Mi"" },
                                    ""limits"": { ""cpu"": ""500m"", ""memory"": ""256Mi"" }
                                }
                            },
                            {
                                ""name"": ""sidecar"",
                                ""resources"": {
                                    ""requests"": { ""cpu"": ""50m"", ""memory"": ""32Mi"" },
                                    ""limits"": { ""cpu"": ""0.25"", ""memory"": ""128Mi"" }
                                }
                            }
                        ]
                    },
                    ""status"": {
                        ""phase"": ""Running"",
                        ""podIP"": ""10.244.0.10"",
                        ""conditions"": [ { ""type"": ""Ready"", ""status"": ""True"" } ],
                        ""containerStatuses"": [ { ""restartCount"": 1 }, { ""restartCount"": 2 } ]
                    }
                }
            ]
        }";

        var podMetricsJson = @"{
            ""items"": [
                {
                    ""metadata"": { ""name"": ""app-pod-1"", ""namespace"": ""apps"" },
                    ""containers"": [
                        { ""name"": ""app"", ""usage"": { ""cpu"": ""15000000n"", ""memory"": ""128Mi"" } },
                        { ""name"": ""sidecar"", ""usage"": { ""cpu"": ""42000u"", ""memory"": ""64Mi"" } }
                    ]
                }
            ]
        }";

        // Case 1: metrics-server available
        var (clientWithMetrics, _) = CreateMockK8s(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/api/v1/pods")) return Json(podsJson);
            if (path.Contains("/apis/metrics.k8s.io/v1beta1/pods")) return Json(podMetricsJson);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var adapterWithMetrics = new KubernetesAdapter(clientWithMetrics, NullLogger<KubernetesAdapter>.Instance);
        var podsWithMetrics = await adapterWithMetrics.ListPodsAsync();

        var pod = Assert.Single(podsWithMetrics);
        Assert.Equal("app-pod-1", pod.Name);
        Assert.Equal("apps", pod.Namespace);
        Assert.Equal(3, pod.RestartCount);
        Assert.True(pod.IsReady);
        Assert.Equal(57L, pod.CpuUsageMillis);
        Assert.Equal(201_326_592L, pod.MemoryUsageBytes);
        Assert.Equal(150L, pod.CpuRequestMillis);
        Assert.Equal(750L, pod.CpuLimitMillis);
        Assert.Equal(100_663_296L, pod.MemoryRequestBytes);
        Assert.Equal(402_653_184L, pod.MemoryLimitBytes);
        Assert.NotNull(pod.ContainerResources);
        Assert.Equal(2, pod.ContainerResources!.Count);

        var appContainer = Assert.Single(pod.ContainerResources, c => c.Name == "app");
        Assert.Equal(15L, appContainer.CpuUsageMillis);
        Assert.Equal(134_217_728L, appContainer.MemoryUsageBytes);
        Assert.Equal(100L, appContainer.CpuRequestMillis);
        Assert.Equal(500L, appContainer.CpuLimitMillis);
        Assert.Equal(67_108_864L, appContainer.MemoryRequestBytes);
        Assert.Equal(268_435_456L, appContainer.MemoryLimitBytes);

        var sidecarContainer = Assert.Single(pod.ContainerResources, c => c.Name == "sidecar");
        Assert.Equal(42L, sidecarContainer.CpuUsageMillis);
        Assert.Equal(67_108_864L, sidecarContainer.MemoryUsageBytes);
        Assert.Equal(50L, sidecarContainer.CpuRequestMillis);
        Assert.Equal(250L, sidecarContainer.CpuLimitMillis);
        Assert.Equal(33_554_432L, sidecarContainer.MemoryRequestBytes);
        Assert.Equal(134_217_728L, sidecarContainer.MemoryLimitBytes);

        // Case 2: metrics-server unavailable (404)
        var (clientWithoutMetrics, _) = CreateMockK8s(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/api/v1/pods")) return Json(podsJson);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var adapterWithoutMetrics = new KubernetesAdapter(clientWithoutMetrics, NullLogger<KubernetesAdapter>.Instance);
        var podsWithoutMetrics = await adapterWithoutMetrics.ListPodsAsync();

        var podNoMetrics = Assert.Single(podsWithoutMetrics);
        Assert.Null(podNoMetrics.CpuUsageMillis);
        Assert.Null(podNoMetrics.MemoryUsageBytes);
        Assert.Equal(150L, podNoMetrics.CpuRequestMillis);
        Assert.Equal(750L, podNoMetrics.CpuLimitMillis);
        Assert.Equal(100_663_296L, podNoMetrics.MemoryRequestBytes);
        Assert.Equal(402_653_184L, podNoMetrics.MemoryLimitBytes);
        Assert.NotNull(podNoMetrics.ContainerResources);
        Assert.All(podNoMetrics.ContainerResources!, c =>
        {
            Assert.Null(c.CpuUsageMillis);
            Assert.Null(c.MemoryUsageBytes);
        });
    }

    [Fact]
    public async Task ListPodsAsync_AggregatedLimitsAreNull_WhenAnyContainerIsUnbounded()
    {
        static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

        // Mirrors monitoring/prometheus-k8s: a bounded sidecar (config-reloader)
        // alongside an unbounded main container (prometheus). The pod-level
        // aggregate limit must be null (unbounded), not the sidecar's partial sum.
        var podsJson = @"{
            ""items"": [
                {
                    ""metadata"": { ""name"": ""prometheus-k8s-0"", ""namespace"": ""monitoring"" },
                    ""spec"": {
                        ""containers"": [
                            {
                                ""name"": ""prometheus"",
                                ""resources"": {
                                    ""requests"": { ""cpu"": ""400m"", ""memory"": ""400Mi"" }
                                }
                            },
                            {
                                ""name"": ""config-reloader"",
                                ""resources"": {
                                    ""requests"": { ""cpu"": ""1m"", ""memory"": ""10Mi"" },
                                    ""limits"": { ""cpu"": ""10m"", ""memory"": ""50Mi"" }
                                }
                            }
                        ]
                    },
                    ""status"": {
                        ""phase"": ""Running"",
                        ""conditions"": [ { ""type"": ""Ready"", ""status"": ""True"" } ],
                        ""containerStatuses"": [ { ""restartCount"": 0 }, { ""restartCount"": 0 } ]
                    }
                }
            ]
        }";

        var (client, _) = CreateMockK8s(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/api/v1/pods")) return Json(podsJson);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var pods = await adapter.ListPodsAsync();

        var pod = Assert.Single(pods);
        // Neither resource is fully bounded: no aggregated limit may be emitted.
        Assert.Null(pod.CpuLimitMillis);
        Assert.Null(pod.MemoryLimitBytes);
        // Requests remain additive (omitted request ≈ 0).
        Assert.Equal(401L, pod.CpuRequestMillis);
        Assert.Equal(400L * 1024 * 1024 + 10L * 1024 * 1024, pod.MemoryRequestBytes);

        // Per-container breakdown is unchanged so users can still inspect limits.
        Assert.NotNull(pod.ContainerResources);
        Assert.Equal(2, pod.ContainerResources!.Count);

        var prometheus = Assert.Single(pod.ContainerResources, c => c.Name == "prometheus");
        Assert.Equal(400L, prometheus.CpuRequestMillis);
        Assert.Null(prometheus.CpuLimitMillis);
        Assert.Equal(400L * 1024 * 1024, prometheus.MemoryRequestBytes);
        Assert.Null(prometheus.MemoryLimitBytes);

        var reloader = Assert.Single(pod.ContainerResources, c => c.Name == "config-reloader");
        Assert.Equal(10L, reloader.CpuLimitMillis);
        Assert.Equal(50L * 1024 * 1024, reloader.MemoryLimitBytes);
    }

    [Fact]
    public async Task ListPodsAsync_PropagatesOwnerReferences_AndIgnoresMalformedMetricsTokens()
    {
        const string podsJson = """
        {
          "apiVersion": "v1",
          "kind": "PodList",
          "items": [
            {
              "metadata": {
                "name": "api-7d9c8-aaa",
                "namespace": "apps",
                "ownerReferences": [
                  { "kind": "ReplicaSet", "name": "api-7d9c8" }
                ]
              },
              "spec": {
                "nodeName": "worker-1",
                "containers": [
                  { "name": "app", "image": "api:1.0" }
                ]
              },
              "status": {
                "phase": "Running",
                "conditions": [{ "type": "Ready", "status": "True" }]
              }
            }
          ]
        }
        """;

        const string malformedMetricsJson = """
        {
          "apiVersion": "metrics.k8s.io/v1beta1",
          "kind": "PodMetricsList",
          "items": [
            {
              "metadata": { "name": "bad-pod", "namespace": "apps" },
              "containers": [
                { "name": "c1", "usage": { "cpu": 123, "memory": null } }
              ]
            },
            {
              "metadata": { "name": "api-7d9c8-aaa", "namespace": "apps" },
              "containers": [
                { "name": "app", "usage": { "cpu": "50m", "memory": "64Mi" } }
              ]
            }
          ]
        }
        """;

        static HttpResponseMessage JsonResponse(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

        var (client, _) = CreateMockK8s(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path.EndsWith("/api/v1/pods")) return JsonResponse(podsJson);
            if (path.Contains("/apis/metrics.k8s.io/v1beta1/pods")) return JsonResponse(malformedMetricsJson);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var pods = await adapter.ListPodsAsync();

        var pod = Assert.Single(pods);
        Assert.NotNull(pod.OwnerReferences);
        var owner = Assert.Single(pod.OwnerReferences!);
        Assert.Equal("ReplicaSet", owner.Kind);
        Assert.Equal("api-7d9c8", owner.Name);
        Assert.Equal(50L, pod.CpuUsageMillis);
        Assert.Equal(64L * 1024L * 1024L, pod.MemoryUsageBytes);
    }

    [Fact]
    public async Task ListPodsAsync_MapsEffectiveStatuses_InitWaitingCrashLoopUnschedulableAndTerminating()
    {
        var podsJson = """
        {
          "items": [
            {
              "metadata": { "name": "pod-init", "namespace": "apps" },
              "spec": { "containers": [{ "name": "app", "image": "nginx" }], "initContainers": [{ "name": "migrate", "image": "busybox" }] },
              "status": {
                "phase": "Pending",
                "initContainerStatuses": [
                  { "name": "migrate", "ready": false, "restartCount": 0, "state": { "waiting": { "reason": "PodInitializing" } } }
                ]
              }
            },
            {
              "metadata": { "name": "pod-crash", "namespace": "apps" },
              "spec": { "containers": [{ "name": "app", "image": "myimg:1" }] },
              "status": {
                "phase": "Running",
                "containerStatuses": [
                  {
                    "name": "app",
                    "ready": false,
                    "restartCount": 4,
                    "state": { "waiting": { "reason": "CrashLoopBackOff", "message": "back-off 5m0s restarting failed container" } },
                    "lastState": { "terminated": { "reason": "Error", "message": "FATAL: database connection refused", "exitCode": 1 } }
                  }
                ]
              }
            },
            {
              "metadata": { "name": "pod-unsched", "namespace": "apps" },
              "spec": { "containers": [{ "name": "app", "image": "nginx" }] },
              "status": {
                "phase": "Pending",
                "conditions": [
                  { "type": "PodScheduled", "status": "False", "reason": "Unschedulable", "message": "0/3 nodes are available: Insufficient nvidia.com/gpu" }
                ]
              }
            },
            {
              "metadata": { "name": "pod-term", "namespace": "apps", "deletionTimestamp": "2026-12-18T00:00:00Z" },
              "spec": { "containers": [{ "name": "app", "image": "nginx" }] },
              "status": { "phase": "Running" }
            }
          ]
        }
        """;

        var (client, _) = CreateMockK8s(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/api/v1/pods"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(podsJson, Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);
        var pods = await adapter.ListPodsAsync();

        var initPod = pods.Single(p => p.Name == "pod-init");
        Assert.Equal("Init:0/1", initPod.EffectiveStatus);
        Assert.Single(initPod.InitContainerStatuses!);

        var crashPod = pods.Single(p => p.Name == "pod-crash");
        Assert.Equal("CrashLoopBackOff", crashPod.EffectiveStatus);
        Assert.Equal("FATAL: database connection refused", crashPod.StatusMessage);
        Assert.Equal(1, crashPod.ContainerStatuses!.Single().LastExitCode);

        var unschedPod = pods.Single(p => p.Name == "pod-unsched");
        Assert.Equal("Unschedulable", unschedPod.EffectiveStatus);
        Assert.Contains("Insufficient nvidia.com/gpu", unschedPod.StatusMessage);

        var termPod = pods.Single(p => p.Name == "pod-term");
        Assert.True(termPod.IsTerminating);
        Assert.Equal("Terminating", termPod.EffectiveStatus);
    }

    [Fact]
    public async Task GetPodLogsDetailedAsync_ParsesBadRequestContainerCreatingAndPreviousUnavailable()
    {
        var (client, _) = CreateMockK8s(req =>
        {
            var q = req.RequestUri!.Query;
            if (q.Contains("previous=true"))
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest)
                {
                    Content = new StringContent("""{"kind":"Status","status":"Failure","message":"previous terminated container \"app\" in pod \"web-1\" not found","code":400}""", Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"kind":"Status","status":"Failure","message":"container \"app\" in pod \"web-1\" is waiting to start: ContainerCreating","code":400}""", Encoding.UTF8, "application/json")
            };
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);

        var waiting = await adapter.GetPodLogsDetailedAsync("default", "web-1", "app", 100, previous: false);
        Assert.True(waiting.IsContainerUnavailable);
        Assert.Equal("ContainerCreating", waiting.UnavailableReason);
        Assert.Contains("ContainerCreating", waiting.UnavailableMessage);
        Assert.Equal(string.Empty, waiting.Logs);

        var prev = await adapter.GetPodLogsDetailedAsync("default", "web-1", "app", 100, previous: true);
        Assert.True(prev.IsContainerUnavailable);
        Assert.Equal("NoPreviousLogs", prev.UnavailableReason);
    }

    [Fact]
    public async Task DescribeResourceAsync_CoversDeploymentRollupNodePvcSecretRedactionAndCrd()
    {
        var (client, _) = CreateMockK8s(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            string? json = path switch
            {
                "/apis/apps/v1/namespaces/apps/deployments/web" => """
                    {
                      "apiVersion":"apps/v1","kind":"Deployment",
                      "metadata":{"name":"web","namespace":"apps","uid":"dep-1"},
                      "spec":{"replicas":2,"selector":{"matchLabels":{"app":"web"}},"template":{"spec":{"containers":[{"name":"web","image":"nginx:1.27"}]}}},
                      "status":{"replicas":2,"readyReplicas":1,"availableReplicas":1,"conditions":[{"type":"Available","status":"False","reason":"MinimumReplicasUnavailable","message":"Deployment does not have minimum availability."}]}
                    }
                    """,
                "/apis/apps/v1/namespaces/apps/replicasets" => """
                    {"items":[{"metadata":{"name":"web-rs1","namespace":"apps","ownerReferences":[{"kind":"Deployment","name":"web"}]}}]}
                    """,
                "/api/v1/namespaces/apps/pods" => """
                    {"items":[{"metadata":{"name":"web-rs1-pod1","namespace":"apps","ownerReferences":[{"kind":"ReplicaSet","name":"web-rs1"}]},"spec":{"containers":[{"name":"web","image":"nginx:1.27"}]},"status":{"phase":"Pending","containerStatuses":[{"name":"web","ready":false,"state":{"waiting":{"reason":"ImagePullBackOff","message":"Back-off pulling image"}}}]}}]}
                    """,
                "/api/v1/namespaces/apps/events" => """
                    {"items":[
                      {"metadata":{"name":"ev1","namespace":"apps"},"type":"Warning","reason":"Failed","message":"Failed to pull image","involvedObject":{"kind":"Pod","name":"web-rs1-pod1"}},
                      {"metadata":{"name":"ev2","namespace":"apps"},"type":"Normal","reason":"ScalingReplicaSet","message":"Scaled up replica set web-rs1","involvedObject":{"kind":"Deployment","name":"web"}},
                      {"metadata":{"name":"ev3","namespace":"apps"},"type":"Warning","reason":"ProvisioningFailed","message":"no storage","involvedObject":{"kind":"PersistentVolumeClaim","name":"data-pvc"}}
                    ]}
                    """,
                "/api/v1/nodes/kube-host-07" => """
                    {"apiVersion":"v1","kind":"Node","metadata":{"name":"kube-host-07"},"spec":{"taints":[{"key":"gpu","value":"true","effect":"NoSchedule"}]},"status":{"conditions":[{"type":"Ready","status":"True"}],"capacity":{"cpu":"8","nvidia.com/gpu":"1"},"allocatable":{"cpu":"8","nvidia.com/gpu":"1"}}}
                    """,
                "/api/v1/events" => """{"items":[]}""",
                "/api/v1/namespaces/apps/persistentvolumeclaims/data-pvc" => """
                    {"apiVersion":"v1","kind":"PersistentVolumeClaim","metadata":{"name":"data-pvc","namespace":"apps"},"spec":{"storageClassName":"longhorn","accessModes":["ReadWriteOnce"],"resources":{"requests":{"storage":"10Gi"}}},"status":{"phase":"Pending"}}
                    """,
                "/api/v1/namespaces/apps/secrets/db-creds" => """
                    {
                      "apiVersion":"v1","kind":"Secret",
                      "metadata":{
                        "name":"db-creds","namespace":"apps",
                        "annotations":{
                          "cert-manager.io/certificate-name":"db-cert",
                          "kubectl.kubernetes.io/last-applied-configuration":"{\"apiVersion\":\"v1\",\"kind\":\"Secret\",\"data\":{\"password\":\"c3VwZXJzZWNyZXQ=\"}}"
                        }
                      },
                      "type":"Opaque","data":{"password":"c3VwZXJzZWNyZXQ="}
                    }
                    """,
                "/apis/apiextensions.k8s.io/v1/customresourcedefinitions" => """
                    {"items":[{"metadata":{"name":"certificates.cert-manager.io"},"spec":{"group":"cert-manager.io","scope":"Namespaced","names":{"kind":"Certificate","plural":"certificates","singular":"certificate"},"versions":[{"name":"v1","served":true}]}}]}
                    """,
                "/apis/cert-manager.io/v1/namespaces/apps/certificates/tls-cert" => """
                    {"apiVersion":"cert-manager.io/v1","kind":"Certificate","metadata":{"name":"tls-cert","namespace":"apps"},"spec":{"secretName":"tls-secret"},"status":{"conditions":[{"type":"Ready","status":"True","reason":"Ready","message":"Certificate is up to date"}]}}
                    """,
                _ => null
            };

            return json != null
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var adapter = new KubernetesAdapter(client, NullLogger<KubernetesAdapter>.Instance);

        var dep = await adapter.DescribeResourceAsync("Deployment", "web", "apps");
        Assert.NotNull(dep);
        Assert.Equal("Error", dep!.StatusSeverity);
        Assert.Single(dep.RelatedPods!);
        Assert.Equal("ImagePullBackOff", dep.RelatedPods![0].EffectiveStatus);
        Assert.Equal(2, dep.Events.Count); // rolled up Deployment + Pod event, excluding unrelated PVC

        var node = await adapter.DescribeResourceAsync("Node", "kube-host-07", "cluster-wide");
        Assert.NotNull(node);
        Assert.True(node!.IsClusterScoped);
        Assert.Contains(node.Sections, s => s.Title == "Capacity & Allocatable" && s.Items.Any(i => i.Key == "nvidia.com/gpu"));

        var pvc = await adapter.DescribeResourceAsync("PersistentVolumeClaim", "data-pvc", "apps");
        Assert.NotNull(pvc);
        Assert.Equal("Warning", pvc!.StatusSeverity);
        Assert.Contains(pvc.Events, e => e.Reason == "ProvisioningFailed");

        var secret = await adapter.DescribeResourceAsync("Secret", "db-creds", "apps");
        Assert.NotNull(secret);
        Assert.True(secret!.SecretsMasked);
        Assert.DoesNotContain("c3VwZXJzZWNyZXQ=", secret.LiveYaml);
        Assert.Contains("REDACTED", secret.LiveYaml);
        Assert.Equal("db-cert", secret.Annotations["cert-manager.io/certificate-name"]);
        Assert.StartsWith("<REDACTED:", secret.Annotations["kubectl.kubernetes.io/last-applied-configuration"]);
        Assert.DoesNotContain("c3VwZXJzZWNyZXQ=", secret.Annotations["kubectl.kubernetes.io/last-applied-configuration"]);

        var cert = await adapter.DescribeResourceAsync("Certificate", "tls-cert", "apps", "cert-manager.io/v1");
        Assert.NotNull(cert);
        Assert.Equal("Healthy", cert!.StatusSeverity);
        Assert.Contains("Certificate is up to date", cert.Conditions.Single().Message);
    }
}
