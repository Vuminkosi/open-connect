using System.Runtime.CompilerServices;
using System.Text.Json;
using OpenConnect.Abstractions;
using OpenConnect.Transport.Nats;
using OpenConnect.Transport.Nats.AgentEvents;
using Xunit;

namespace OpenConnect.Transport.Tests.AgentEvents;

public sealed class JetStreamAgentEventSubscriptionTests
{
    private static readonly CommittedAgentEvent Event = new(Guid.NewGuid(), "tenant", "session", "execution", "agent",
        AgentExecutionMode.Operational, "task.completed", 1, "projection:1", DateTimeOffset.UtcNow);

    [Fact]
    public async Task Filters_and_acks_only_after_consumer_advances()
    {
        var broker = new FakeJetStream(new Delivery(Event));
        var subscription = new JetStreamAgentEventSubscription(broker);
        await using var enumerator = subscription.SubscribeAsync(new("consumer", ["task.completed"])).GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(0, broker.Delivery.AckCount);
        Assert.Equal("consumer", broker.ConsumerName);
        Assert.Equal(new[] { "task.completed" }, broker.Types);
        Assert.False(await enumerator.MoveNextAsync());
        Assert.Equal(1, broker.Delivery.AckCount);
        Assert.Equal(0, broker.Delivery.NakCount);
    }

    [Fact]
    public async Task Disposed_or_failed_processing_naks_for_redelivery()
    {
        var delivery = new Delivery(Event);
        var subscription = new JetStreamAgentEventSubscription(new FakeJetStream(delivery));
        await using (var enumerator = subscription.SubscribeAsync(new("consumer", ["task.completed"])).GetAsyncEnumerator())
        {
            Assert.True(await enumerator.MoveNextAsync());
            // Disposing before asking for another item means downstream processing did not complete.
        }
        Assert.Equal(1, delivery.NakCount);
        Assert.Equal(0, delivery.AckCount);
    }

    [Fact]
    public async Task Outbox_publisher_uses_event_id_for_deduplication()
    {
        var broker = new PublishBroker();
        await new OutboxEventPublisher(broker).PublishAsync(Event);
        Assert.Equal(OutboxEventPublisher.Subject, broker.Subject);
        Assert.Equal(Event.EventId.ToString("D"), broker.MessageId);
        Assert.Equal(Event, JsonSerializer.Deserialize<CommittedAgentEvent>(broker.Payload!));
    }

    [Fact]
    public async Task V1_malformed_message_is_terminated_and_stream_continues_to_valid_event()
    {
        var poison = new TerminatableDelivery(System.Text.Encoding.UTF8.GetBytes("{not-json"));
        var valid = new TerminatableDelivery(Event);
        var subscription = new JetStreamAgentEventSubscription(new MultiFakeJetStream(poison, valid));
        var received = new List<CommittedAgentEvent>();

        await foreach (var item in subscription.SubscribeAsync(new("consumer", ["task.completed"])))
            received.Add(item);

        Assert.Single(received);
        Assert.Equal(Event.EventId, received[0].EventId);
        Assert.Equal(1, poison.TermCount);
        Assert.Equal(0, poison.NakCount);
        Assert.Equal(1, valid.AckCount);
    }

    [Fact]
    public async Task V1_empty_id_or_type_is_dead_lettered_and_stream_continues()
    {
        var emptyIdEvent = Event with { EventId = Guid.Empty };
        var blankTypeEvent = Event with { EventType = "   " };
        var d1 = new TerminatableDelivery(emptyIdEvent);
        var d2 = new TerminatableDelivery(blankTypeEvent);
        var d3 = new TerminatableDelivery(Event);
        var deadLetters = new List<string>();

        var subscription = new JetStreamAgentEventSubscription(
            new MultiFakeJetStream(d1, d2, d3),
            batchSize: 32,
            deadLetterAsync: (_, reason, _) => { deadLetters.Add(reason); return ValueTask.CompletedTask; });

        var received = new List<CommittedAgentEvent>();
        await foreach (var item in subscription.SubscribeAsync(new("consumer", ["task.completed"])))
            received.Add(item);

        Assert.Single(received);
        Assert.Equal(2, deadLetters.Count);
        Assert.Equal(1, d1.TermCount);
        Assert.Equal(1, d2.TermCount);
        Assert.Equal(1, d3.AckCount);
    }

    [Fact]
    public async Task V1_ack_failure_after_processing_does_not_double_settle_with_nak()
    {
        var failingAck = new Delivery(Event, throwOnAck: true);
        var subscription = new JetStreamAgentEventSubscription(new FakeJetStream(failingAck));

        await using var enumerator = subscription.SubscribeAsync(new("consumer", ["task.completed"])).GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await enumerator.MoveNextAsync());

        Assert.Equal(1, failingAck.AckCount);
        Assert.Equal(0, failingAck.NakCount);
    }

    [Fact]
    public async Task V2_malformed_and_empty_id_messages_are_terminated_and_stream_continues()
    {
        var garbage = new TerminatableDeliveryV2(System.Text.Encoding.UTF8.GetBytes("not-json"));
        var emptyId = new TerminatableDeliveryV2(Event with { EventId = Guid.Empty });
        var blankType = new TerminatableDeliveryV2(Event with { EventType = "" });
        var valid = new TerminatableDeliveryV2(Event);
        var deadLetters = new List<string>();

        var subscription = new JetStreamAgentEventSubscriptionV2(
            new MultiFakeJetStreamV2(garbage, emptyId, blankType, valid),
            batchSize: 32,
            deadLetterAsync: (_, reason, _) => { deadLetters.Add(reason); return ValueTask.CompletedTask; });

        var received = new List<CommittedAgentEvent>();
        await foreach (var item in subscription.SubscribeAsync(new("consumer", ["task.completed"])))
        {
            received.Add(item.Event);
            await item.AckAsync(CancellationToken.None);
        }

        Assert.Single(received);
        Assert.Equal(Event.EventId, received[0].EventId);
        Assert.Equal(3, deadLetters.Count);
        Assert.Equal(1, garbage.TermCount);
        Assert.Equal(1, emptyId.TermCount);
        Assert.Equal(1, blankType.TermCount);
        Assert.Equal(0, garbage.NakCount);
        Assert.Equal(1, valid.AckCount);
    }

    [Fact]
    public async Task V2_ack_failure_after_processing_propagates_without_naking()
    {
        var failingAck = new TerminatableDeliveryV2(Event, throwOnAck: true);
        var subscription = new JetStreamAgentEventSubscriptionV2(new MultiFakeJetStreamV2(failingAck));

        await foreach (var item in subscription.SubscribeAsync(new("consumer", ["task.completed"])))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await item.AckAsync(CancellationToken.None));
        }

        Assert.Equal(1, failingAck.AckCount);
        Assert.Equal(0, failingAck.NakCount);
    }

    [Fact]
    public async Task Invalid_max_deliver_is_rejected_for_v1_and_v2()
    {
        var v1 = new JetStreamAgentEventSubscription(new MultiFakeJetStream());
        var v2 = new JetStreamAgentEventSubscriptionV2(new MultiFakeJetStreamV2());
        var badOptions = new AgentEventSubscriptionOptions("consumer", ["task.completed"]) { MaxDeliver = 0 };

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        {
            await foreach (var _ in v1.SubscribeAsync(badOptions))
            {
            }
        });

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        {
            await foreach (var _ in v2.SubscribeAsync(badOptions))
            {
            }
        });
    }

    private sealed class FakeJetStream(Delivery delivery) : IAgentEventJetStream
    {
        public Delivery Delivery => delivery;
        public string? ConsumerName { get; private set; }
        public IReadOnlyCollection<string>? Types { get; private set; }
        public async IAsyncEnumerable<IAgentEventDelivery> FetchAsync(string consumerName, IReadOnlyCollection<string> eventTypes,
            int batchSize, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            ConsumerName = consumerName;
            Types = eventTypes;
            yield return delivery;
            await Task.CompletedTask;
        }
    }

    private sealed class MultiFakeJetStream(params IAgentEventDelivery[] deliveries) : IAgentEventJetStream
    {
        public async IAsyncEnumerable<IAgentEventDelivery> FetchAsync(string consumerName, IReadOnlyCollection<string> eventTypes,
            int batchSize, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (var d in deliveries)
                yield return d;
            await Task.CompletedTask;
        }
    }

    private sealed class MultiFakeJetStreamV2(params IAgentEventDeliveryV2[] deliveries) : IAgentEventJetStreamV2
    {
        public async IAsyncEnumerable<IAgentEventDeliveryV2> FetchAsync(string consumerName, IReadOnlyCollection<string> eventTypes,
            int batchSize, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (var d in deliveries)
                yield return d;
            await Task.CompletedTask;
        }
    }

    private sealed class Delivery(CommittedAgentEvent value, bool throwOnAck = false) : IAgentEventDelivery
    {
        public ReadOnlyMemory<byte> Data { get; } = JsonSerializer.SerializeToUtf8Bytes(value);
        public int AckCount { get; private set; }
        public int NakCount { get; private set; }
        public ValueTask AckAsync(CancellationToken cancellationToken)
        {
            AckCount++;
            if (throwOnAck)
                throw new InvalidOperationException("Simulated broker ACK failure.");
            return ValueTask.CompletedTask;
        }
        public ValueTask NakAsync(CancellationToken cancellationToken) { NakCount++; return ValueTask.CompletedTask; }
    }

    private sealed class TerminatableDelivery : IAgentEventDelivery, ITerminatableAgentEventDelivery
    {
        public TerminatableDelivery(CommittedAgentEvent value) => Data = JsonSerializer.SerializeToUtf8Bytes(value);
        public TerminatableDelivery(byte[] raw) => Data = raw;
        public ReadOnlyMemory<byte> Data { get; }
        public int AckCount { get; private set; }
        public int NakCount { get; private set; }
        public int TermCount { get; private set; }
        public ValueTask AckAsync(CancellationToken cancellationToken) { AckCount++; return ValueTask.CompletedTask; }
        public ValueTask NakAsync(CancellationToken cancellationToken) { NakCount++; return ValueTask.CompletedTask; }
        public ValueTask TermAsync(string? reason, CancellationToken cancellationToken) { TermCount++; return ValueTask.CompletedTask; }
    }

    private sealed class TerminatableDeliveryV2 : IAgentEventDeliveryV2, ITerminatableAgentEventDelivery
    {
        private readonly bool _throwOnAck;
        public TerminatableDeliveryV2(CommittedAgentEvent value, bool throwOnAck = false)
        {
            Data = JsonSerializer.SerializeToUtf8Bytes(value);
            _throwOnAck = throwOnAck;
        }
        public TerminatableDeliveryV2(byte[] raw) => Data = raw;
        public ReadOnlyMemory<byte> Data { get; }
        public bool Redelivered => false;
        public int AckCount { get; private set; }
        public int NakCount { get; private set; }
        public int TermCount { get; private set; }
        public ValueTask AckAsync(CancellationToken cancellationToken)
        {
            AckCount++;
            if (_throwOnAck)
                throw new InvalidOperationException("Simulated broker V2 ACK failure.");
            return ValueTask.CompletedTask;
        }
        public ValueTask NakAsync(string? reason, CancellationToken cancellationToken) { NakCount++; return ValueTask.CompletedTask; }
        public ValueTask TermAsync(string? reason, CancellationToken cancellationToken) { TermCount++; return ValueTask.CompletedTask; }
    }

    private sealed class PublishBroker : IJetStreamPublisher
    {
        public string? Subject { get; private set; }
        public string? MessageId { get; private set; }
        public byte[]? Payload { get; private set; }
        public ValueTask PublishAsync(string subject, ReadOnlyMemory<byte> payload, string messageId, CancellationToken cancellationToken)
        {
            Subject = subject;
            MessageId = messageId;
            Payload = payload.ToArray();
            return ValueTask.CompletedTask;
        }
    }
}
