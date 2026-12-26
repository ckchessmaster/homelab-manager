using System.Net;
using System.Text;
using ControlPlane.Api.Features.Adapters.OPNsense;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ControlPlane.Api.Tests;

public class OPNsenseClientAuditTests
{
    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;
        public List<Uri?> RequestedUris { get; } = [];

        public StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) => _handler = handler;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedUris.Add(request.RequestUri);
            return Task.FromResult(_handler(request));
        }
    }

    private sealed class SingleClientFactory : IHttpClientFactory
    {
        private readonly HttpClient _client;
        public SingleClientFactory(HttpMessageHandler handler) => _client = new HttpClient(handler);
        public HttpClient CreateClient(string name) => _client;
    }

    [Fact]
    public async Task GetFilterRulesAsync_RequestsShowAllFlag_AndParsesRules()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"rows":[{"uuid":"u1","description":"Allow HTTPS","interface":"wan","action":"pass","protocol":"tcp","source_net":"any","destination_net":"wanip","destination_port":"443","enabled":"1"}]}""",
                Encoding.UTF8, "application/json")
        });
        var client = new OPNsenseClient(new SingleClientFactory(handler), NullLogger<OPNsenseClient>.Instance);

        var res = await client.GetFilterRulesAsync("https://fw.example.com", "k", "s");

        Assert.Equal(OPNsenseSourceStatus.Ok, res.SourceStatus);
        Assert.Single(res.Items);
        Assert.Equal("Allow HTTPS", res.Items[0].Description);
        Assert.True(res.Items[0].Enabled);
        Assert.Contains(handler.RequestedUris, u => u != null && u.PathAndQuery.Contains("show_all=1"));
    }

    [Fact]
    public async Task GetNatPortForwardsAsync_ReturnsUnsupportedOn404()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var client = new OPNsenseClient(new SingleClientFactory(handler), NullLogger<OPNsenseClient>.Instance);

        var res = await client.GetNatPortForwardsAsync("https://fw.example.com", "k", "s");

        Assert.Equal(OPNsenseSourceStatus.Unsupported, res.SourceStatus);
        Assert.Empty(res.Items);
    }

    [Fact]
    public async Task GetWireGuardStatusAsync_ParsesRows()
    {
        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"rows":[{"type":"peer","name":"laptop","public_key":"abc=","endpoint":"203.0.113.50:51820","allowed_ips":"10.10.0.2/32","latest_handshake":"1710934123","transfer_rx":100,"transfer_tx":200}]}""",
                Encoding.UTF8, "application/json")
        });
        var client = new OPNsenseClient(new SingleClientFactory(handler), NullLogger<OPNsenseClient>.Instance);

        var res = await client.GetWireGuardStatusAsync("https://fw.example.com", "k", "s");

        Assert.Equal(OPNsenseSourceStatus.Ok, res.SourceStatus);
        Assert.Single(res.Items);
        Assert.Equal("laptop", res.Items[0].Name);
        Assert.Equal(100, res.Items[0].TransferRx);
    }

    [Fact]
    public async Task GetFirewallStatsAsync_DoesNotReturnFabricatedDefaultsOnError()
    {
        var handler = new StubHttpMessageHandler(_ => throw new HttpRequestException("offline"));
        var client = new OPNsenseClient(new SingleClientFactory(handler), NullLogger<OPNsenseClient>.Instance);

        var stats = await client.GetFirewallStatsAsync("https://fw.example.com", "k", "s");

        Assert.Equal(0, stats.TotalFilterRules);
        Assert.Equal(0, stats.TotalAliases);
        Assert.Equal(0, stats.PfStatesCurrent);
        Assert.Equal(0, stats.PfStatesMax);
        Assert.Equal(0, stats.RecentBlockedPacketsCount);
    }
}
