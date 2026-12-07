using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Docs.AssistantHost;
using OpenConnect.Docs.AssistantHost.Identity;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class ProductionMessagingWorkerTransportTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadinessRequiresAnActuallyReadyWorker(bool ready)
    {
        using var services = new ServiceCollection().AddSingleton<IMessagingWorkerClient>(new Worker(ready)).BuildServiceProvider();
        Assert.Equal(ready, await ProductionReadiness.IsMessagingWorkerReadyAsync(services, CancellationToken.None));
    }

    [Fact]
    public void UsesPrivateEndpointAndDecodesTheWorkerSigningKey()
    {
        var options = ProductionMessagingWorkerTransport.ResolveOptions(Configuration());
        Assert.True(options.Enabled);
        Assert.True(options.RequireEncryption);
        Assert.False(options.AllowUnencryptedFallback);
        Assert.Equal("https://worker-tls:8442/", options.WorkerEndpoint);
        Assert.Equal(Enumerable.Repeat((byte)0xab, 32), options.SigningKey);
    }

    [Theory]
    [InlineData("Workers:MutualTls:Enabled", "false")]
    [InlineData("Workers:IMessaging:Endpoint", "http://worker-tls:8442/")]
    [InlineData("Workers:IMessaging:Endpoint", "https://worker-tls:8442/path")]
    [InlineData("Workers:IMessaging:Endpoint", "https://user:secret@worker-tls:8442/")]
    [InlineData("OPENCONNECT_WORKER_TOKEN", "bad token")]
    [InlineData("OPENCONNECT_WORKER_SIGNING_KEY", "abcd")]
    public void RejectsUntrustedOrInvalidConfiguration(string key, string value)
    {
        var configuration = Configuration();
        configuration[key] = value;
        Assert.Throws<InvalidOperationException>(() => ProductionMessagingWorkerTransport.ResolveOptions(configuration));
    }

    private static IConfiguration Configuration() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Workers:MutualTls:Enabled"] = "true",
        ["Workers:IMessaging:Endpoint"] = "https://worker-tls:8442/",
        ["OPENCONNECT_WORKER_TOKEN"] = "fixture-token",
        ["OPENCONNECT_WORKER_SIGNING_KEY"] = string.Concat(Enumerable.Repeat("ab", 32))
    }).Build();

    private sealed class Worker(bool ready) : IMessagingWorkerClient
    {
        public ValueTask<MessagingWorkerResult> ExecuteAsync(MessagingWorkerCommand command, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public ValueTask<MessagingWorkerReadiness> CheckReadinessAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new MessagingWorkerReadiness(ready, []));
    }
}
