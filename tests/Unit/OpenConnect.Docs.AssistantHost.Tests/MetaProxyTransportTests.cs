using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Configuration;
using OpenConnect.Docs.AssistantHost.Execution;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class MetaProxyTransportTests
{
    [Fact]
    public void RejectsUnapprovedProxyAndDestination()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, new string('a', 43));
            var configuration = new ConfigurationManager();
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OPENCONNECT_META_PROXY_URL"] = "http://meta-egress:8080",
                ["OPENCONNECT_META_PROXY_TOKEN_FILE"] = path
            });
            using var transport = new MetaProxyTransport(configuration, new Uri("https://api.meta.ai/v1"));
            Assert.Throws<InvalidOperationException>(() => new MetaProxyTransport(configuration, new Uri("https://other.example/v1")));
            configuration["OPENCONNECT_META_PROXY_URL"] = "http://other.example:8080";
            Assert.Throws<InvalidOperationException>(() => new MetaProxyTransport(configuration, new Uri("https://api.meta.ai/v1")));
            configuration["OPENCONNECT_META_PROXY_URL"] = null;
            Assert.Throws<InvalidOperationException>(() => new MetaProxyTransport(configuration, new Uri("https://api.meta.ai/v1"), required: true));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task SendsAuthenticatedConnectAfterProxyChallenge()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var token = new string('a', 43);
        var expected = "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("openconnect:" + token));
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = Task.Run(async () =>
        {
            try
            {
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    using var socket = await listener.AcceptTcpClientAsync(timeout.Token);
                    await using var stream = socket.GetStream();
                    var buffer = new byte[8192];
                    var length = 0;
                    while (length < buffer.Length)
                    {
                        var count = await stream.ReadAsync(buffer.AsMemory(length), timeout.Token);
                        if (count == 0)
                            break;
                        length += count;
                        if (Encoding.ASCII.GetString(buffer, 0, length).Contains("\r\n\r\n", StringComparison.Ordinal))
                            break;
                    }
                    var headers = Encoding.ASCII.GetString(buffer, 0, length);
                    if (headers.Contains("Proxy-Authorization: " + expected, StringComparison.OrdinalIgnoreCase))
                    {
                        received.TrySetResult(headers);
                        await stream.WriteAsync("HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), timeout.Token);
                        return;
                    }
                    await stream.WriteAsync("HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"OpenConnect Meta Relay\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), timeout.Token);
                }
            }
            catch (Exception exception) { received.TrySetException(exception); }
        }, timeout.Token);
        try
        {
            using var client = new HttpClient(MetaProxyTransport.CreateHandler(new Uri($"http://127.0.0.1:{port}"), token));
            await Assert.ThrowsAnyAsync<HttpRequestException>(async () => await client.GetAsync("https://api.meta.ai/v1", timeout.Token));
            var headers = await received.Task.WaitAsync(timeout.Token);
            Assert.StartsWith("CONNECT api.meta.ai:443 ", headers, StringComparison.Ordinal);
            await server;
        }
        finally { listener.Stop(); }
    }
}
