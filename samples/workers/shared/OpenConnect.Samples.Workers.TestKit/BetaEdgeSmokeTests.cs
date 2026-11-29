using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Xunit;

namespace OpenConnect.Samples.Workers.TestKit;

public sealed class BetaEdgeSmokeTests
{
    [BetaEdgeFact]
    public void RequiredLiveProviderTestsMustBeConfigured()
    {
        Assert.Equal("1", Environment.GetEnvironmentVariable("OPENCONNECT_LIVEUI_REAL_PROVIDER_RUN"));
        foreach (var name in new[]
        {
            "OPENCONNECT_LIVEUI_REAL_PROVIDER_ENDPOINT",
            "OPENCONNECT_LIVEUI_REAL_PROVIDER_MODEL",
            "OPENCONNECT_LIVEUI_WORKER_ENDPOINT",
        })
            Assert.False(string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name)),
                $"Required live-provider acceptance setting {name} is missing.");
        Assert.NotNull(LiveProviderConfiguration.GetApiKey());
        Assert.NotNull(LiveProviderConfiguration.GetWorkerToken());
    }

    [BetaEdgeFact]
    public async Task EdgeTlsAndCloudReadinessAreAvailable()
    {
        var origin = Environment.GetEnvironmentVariable("OC_BETA_EDGE_ORIGIN");
        var publicHost = Environment.GetEnvironmentVariable("OC_BETA_PUBLIC_HOST");
        Assert.True(Uri.TryCreate(origin, UriKind.Absolute, out var edge));
        Assert.Equal(Uri.UriSchemeHttps, edge!.Scheme);
        Assert.True(edge.AbsolutePath == "/" && string.IsNullOrEmpty(edge.Query) &&
            string.IsNullOrEmpty(edge.Fragment) && string.IsNullOrEmpty(edge.UserInfo));
        Assert.False(string.IsNullOrWhiteSpace(publicHost));
        Assert.True(Uri.CheckHostName(publicHost) is UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6);

        // Connect to the Compose edge but validate TLS against the public hostname.
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectCallback = async (_, cancellationToken) =>
            {
                var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(edge.Host, edge.Port, cancellationToken);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(70) };
        var publicOrigin = new UriBuilder(Uri.UriSchemeHttps, publicHost!, edge.Port).Uri;
        using var live = await client.GetAsync(new Uri(publicOrigin, "/health/live"));
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        using (var body = JsonDocument.Parse(await live.Content.ReadAsStringAsync()))
            Assert.Equal("live", body.RootElement.GetProperty("status").GetString());
        using var ready = await client.GetAsync(new Uri(publicOrigin, "/cloud/v1/health/ready"));
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
    }
}

public sealed class BetaEdgeFactAttribute : FactAttribute
{
    public BetaEdgeFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("OC_BETA_EDGE_ORIGIN") is null)
            Skip = "Set OC_BETA_EDGE_ORIGIN and OC_BETA_PUBLIC_HOST to test the beta edge.";
    }
}
