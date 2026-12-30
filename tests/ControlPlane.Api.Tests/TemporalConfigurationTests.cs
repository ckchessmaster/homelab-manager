using ControlPlane.Api.Features.Orchestration.Temporal;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Temporalio.Client;
using Temporalio.Extensions.Hosting;
using Xunit;

namespace ControlPlane.Api.Tests;

public class TemporalConfigurationTests
{
    [Fact]
    public void AddTemporalOrchestration_WhenDisabled_DoesNotRegisterTemporalClient()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Temporal:Enabled"] = "false",
                ["Temporal:ServerUrl"] = "localhost:7233"
            })
            .Build();

        services.AddTemporalOrchestration(configuration);

        var provider = services.BuildServiceProvider();
        var client = provider.GetService<ITemporalClient>();
        Assert.Null(client);
    }

    [Fact]
    public void AddTemporalOrchestration_WhenEnabled_RegistersClientAndConfiguresOptions()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Temporal:Enabled"] = "true",
                ["Temporal:ServerUrl"] = "http://127.0.0.1:7233",
                ["Temporal:Namespace"] = "test-namespace",
                ["Temporal:TaskQueue"] = "test-task-queue"
            })
            .Build();

        services.AddLogging();
        services.AddTemporalOrchestration(configuration);

        var provider = services.BuildServiceProvider();

        // Verify options bound
        var options = provider.GetRequiredService<IOptions<TemporalOptions>>().Value;
        Assert.True(options.Enabled);
        Assert.Equal("http://127.0.0.1:7233", options.ServerUrl);
        Assert.Equal("http://127.0.0.1:7233", options.Endpoint);
        Assert.Equal("test-namespace", options.Namespace);
        Assert.Equal("test-task-queue", options.TaskQueue);

        // Verify client registered in DI
        var client = provider.GetService<ITemporalClient>();
        Assert.NotNull(client);
    }

    [Fact]
    public void AddTemporalOrchestration_DefaultOptions_UsesHomelabManagerNamespaceAndTasksQueue()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Temporal:Enabled"] = "true"
            })
            .Build();

        services.AddLogging();
        services.AddTemporalOrchestration(configuration);

        var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<TemporalOptions>>().Value;

        Assert.Equal("homelab-manager", options.Namespace);
        Assert.Equal("homelab-manager-tasks", options.TaskQueue);
        Assert.Equal("localhost:7233", options.Endpoint);
        Assert.False(options.Auth.Enabled);
    }

    [Fact]
    public void TemporalOptions_Endpoint_PrefersAddressOverServerUrl()
    {
        var options = new TemporalOptions
        {
            ServerUrl = "localhost:7233",
            Address = "temporal-frontend.temporal.svc.cluster.local:7233"
        };

        Assert.Equal("temporal-frontend.temporal.svc.cluster.local:7233", options.Endpoint);
    }

    [Fact]
    public void AddTemporalOrchestration_WhenDisabled_SkipsRegistration()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Temporal:Enabled"] = "false",
                ["Temporal:ServerUrl"] = "localhost:7233"
            })
            .Build();

        services.AddTemporalOrchestration(configuration);

        var provider = services.BuildServiceProvider();
        var client = provider.GetService<ITemporalClient>();
        Assert.Null(client);
    }

    [Fact]
    public void AddTemporalOrchestration_WhenEnabled_RegistersClient()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Temporal:Enabled"] = "true",
                ["Temporal:ServerUrl"] = "127.0.0.1:7233"
            })
            .Build();

        services.AddLogging();
        services.AddTemporalOrchestration(configuration);

        var provider = services.BuildServiceProvider();
        var client = provider.GetService<ITemporalClient>();
        Assert.NotNull(client);
    }

    /// <summary>
    /// Regression guard for the "Duplicate activity named RunScheduledSync" startup crash:
    /// Temporalio.Worker.ActivityWorker's constructor throws ArgumentException when two
    /// registered activity definitions share a name. Temporalio strips the Async suffix when
    /// deriving names from [Activity] methods, so identically-named methods on different
    /// activity interfaces collide on the same worker. This test materializes the worker's
    /// registered options exactly as the worker does and asserts every activity name is unique.
    /// </summary>
    [Fact]
    public void AddTemporalOrchestration_WhenEnabled_RegistersUniqueActivityNames()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Temporal:Enabled"] = "true",
                ["Temporal:ServerUrl"] = "http://127.0.0.1:7233",
                ["Temporal:TaskQueue"] = "test-task-queue"
            })
            .Build();

        services.AddLogging();
        services.AddTemporalOrchestration(configuration);

        var provider = services.BuildServiceProvider();

        // Temporalio.Extensions.Hosting registers worker options under the task queue name
        // when no build ID is configured (the default used by AddTemporalOrchestration).
        var optionsMonitor = provider.GetRequiredService<IOptionsMonitor<TemporalWorkerServiceOptions>>();
        var workerOptions = optionsMonitor.Get("test-task-queue");

        var names = workerOptions.Activities.Select(a => a.Name).ToList();
        Assert.NotEmpty(names);

        var duplicates = names
            .GroupBy(n => n, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => $"{g.Key} (x{g.Count()})")
            .ToList();

        Assert.True(
            duplicates.Count == 0,
            $"Duplicate Temporal activity names registered: {string.Join(", ", duplicates)}");

        // Recurring sync activities must keep their unique, domain-specific names.
        Assert.Contains("RunCloudflareSync", names);
        Assert.Contains("RunScheduledScan", names);
        Assert.Contains("RunRetentionSweep", names);
        Assert.Contains("RunAgentBinarySync", names);
        Assert.Contains("RunAuthentikSync", names);
    }
}
