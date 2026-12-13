using System.Text.Json;
using NATS.Client.Core;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Transport.Nats;
using OpenConnect.Transport.Nats.Messaging;
using Xunit;

namespace OpenConnect.Transport.Tests;

public sealed class CoreNatsLiveFactAttribute : FactAttribute
{
    public CoreNatsLiveFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENCONNECT_TEST_CORE_NATS_URL")))
            Skip = "Set OPENCONNECT_TEST_CORE_NATS_URL to a disposable Core NATS broker.";
    }
}

public sealed class CoreNatsLiveTests
{
    [CoreNatsLiveFact]
    [Trait("Category", "NatsLive")]
    public async Task Live_event_reaches_core_subscriber_without_a_JetStream_stream()
    {
        var url = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_CORE_NATS_URL")!;
        var options = NatsOpts.Default with { Url = url, ConnectTimeout = TimeSpan.FromSeconds(5) };
        await using var publisherConnection = new NatsConnection(options);
        await using var subscriberConnection = new NatsConnection(options);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var tenant = new TenantId(Ulid.NewUlid());
        var subject = MessagingNatsSubjects.LiveGateway(tenant, "gw-test");
        await using var subscription = await subscriberConnection.SubscribeCoreAsync<byte[]>(subject, serializer: NatsRawSerializer<byte[]>.Default, cancellationToken: timeout.Token);
        await subscriberConnection.PingAsync(timeout.Token);
        var publisher = new NatsMessagingEventPublisher(new RejectJetStreamPublisher(), new NatsCorePublisher(publisherConnection));
        var envelope = new MessagingEventEnvelope(1, "live-test", "messaging.presence.updated", tenant, null, 1, "cursor", DateTimeOffset.UtcNow, "{}");
        Assert.True(await publisher.PublishLiveAsync(envelope, "gw-test", timeout.Token));
        var received = await subscription.Msgs.ReadAsync(timeout.Token);
        using var json = JsonDocument.Parse(Assert.IsType<byte[]>(received.Data));
        Assert.Equal(tenant.Value.ToString(), json.RootElement.GetProperty("tenantId").GetString());
        Assert.Equal("live-test", json.RootElement.GetProperty("eventId").GetString());
    }

    private sealed class RejectJetStreamPublisher : IJetStreamPublisher
    {
        public ValueTask PublishAsync(string subject, ReadOnlyMemory<byte> payload, string messageId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Live messages must not use JetStream.");
    }
}
