using System.Text;
using OpenConnect.Abstractions;
using OpenConnect.Transport.Nats;
using Xunit;

namespace OpenConnect.Transport.Tests;

public sealed class OutboxRelayTests
{
    private static readonly Guid MessageId = Guid.Parse("123e4567-e89b-42d3-a456-426614174000");
    private static readonly string Json = $$"""{"schemaVersion":"openconnect.v1","messageId":"{{MessageId:D}}","taskId":"task-1","kind":"classification","issuedAt":"2026-01-01T00:00:00Z","expiresAt":"2026-01-01T00:01:00Z","lease":{"leaseId":"123e4567-e89b-42d3-a456-426614174001","fencingToken":1},"payloadRef":"opaque://payload/abc"}""";

    [Fact]
    public async Task Publishes_with_message_id_and_marks_only_after_ack()
    {
        var broker = new FakeBroker();
        var source = new FakeSource(new OutboxEntry(MessageId, "task", Json));
        var relay = new OutboxRelay(source, new NatsPublisher(broker));
        Assert.Equal(1, await relay.RelayOnceAsync("tasks", 10, Guid.NewGuid()));
        Assert.Equal(MessageId.ToString("D"), broker.MessageId);
        Assert.Equal(1, source.MarkCount);
    }

    [Fact]
    public async Task Broker_failure_does_not_mark_entry_delivered()
    {
        var broker = new FakeBroker { Fail = true };
        var source = new FakeSource(new OutboxEntry(MessageId, "task", Json));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new OutboxRelay(source, new NatsPublisher(broker)).RelayOnceAsync("tasks", 1, Guid.NewGuid()));
        Assert.Equal(0, source.MarkCount);
    }

    [Fact]
    public async Task Rejects_raw_payload_fields()
    {
        var broker = new FakeBroker();
        var raw = Json.Replace("\"payloadRef\":", "\"prompt\":\"secret\",\"payloadRef\":");
        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => new NatsPublisher(broker).PublishAsync("tasks", Encoding.UTF8.GetBytes(raw)).AsTask());
        Assert.Null(broker.MessageId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Poison_first_entry_does_not_block_later_valid_entry(bool oversized)
    {
        var poisonId = Guid.NewGuid();
        var poison = oversized ? Json.Replace(MessageId.ToString("D"), poisonId.ToString("D"))
            .Replace("opaque://payload/abc", "opaque://" + new string('x', 65536)) : "not-json";
        var source = new BatchSource([new(poisonId, "task", poison), new(MessageId, "task", Json)]);
        var broker = new FakeBroker();
        await Assert.ThrowsAnyAsync<Exception>(() =>
            new OutboxRelay(source, new NatsPublisher(broker)).RelayOnceAsync("tasks", 2, Guid.NewGuid()));
        Assert.Equal(MessageId.ToString("D"), broker.MessageId);
        Assert.Equal([MessageId], source.Delivered);
    }

    [Fact]
    public async Task Cancellation_stops_the_batch_immediately()
    {
        using var cancelled = new CancellationTokenSource();
        var source = new BatchSource([new(MessageId, "task", Json), new(MessageId, "task", Json)]);
        var broker = new CancellingBroker(cancelled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new OutboxRelay(source, new NatsPublisher(broker)).RelayOnceAsync("tasks", 2, Guid.NewGuid(), cancelled.Token));
        Assert.Equal(1, broker.Calls);
        Assert.Empty(source.Delivered);
    }

    private sealed class CancellingBroker(CancellationTokenSource cancelled) : IJetStreamPublisher
    {
        public int Calls { get; private set; }
        public ValueTask PublishAsync(string subject, ReadOnlyMemory<byte> payload, string messageId, CancellationToken ct)
        {
            Calls++;
            cancelled.Cancel();
            ct.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BatchSource(IReadOnlyList<OutboxEntry> entries) : IOutboxRelaySource
    {
        public List<Guid> Delivered { get; } = [];
        public Task<IReadOnlyList<OutboxEntry>> GetPendingAsync(int limit, CancellationToken cancellationToken) => Task.FromResult(entries);
        public Task MarkDeliveredAsync(Guid entryId, Guid leaseId, CancellationToken cancellationToken)
        {
            Delivered.Add(entryId);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task CommittedPublisher_UsesStoredSubjectAndValidatesWorkerAndMessagingSeparately()
    {
        var broker = new FakeBroker();
        var publisher = new CommittedEnvelopePublisher(broker);
        await publisher.PublishAsync("oc.v1.notifications.inapp", MessageId.ToString("D"), Json);
        Assert.Equal("oc.v1.notifications.inapp", broker.Subject);
        Assert.Equal(MessageId.ToString("D"), broker.MessageId);

        const string message = """{"schemaVersion":1,"eventId":"msg-1","type":"messaging.message.committed","conversationId":"conv-1","sequence":1,"occurredAt":"2026-01-01T00:00:00Z","payload":{"messageId":"m-1","protocol":"v1","epoch":1,"ciphertext":"YQ==","nonce":"Yg==","authTag":"Yw==","payloadDigestSha256":"0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"}}""";
        const string subject = "oc.v1.messaging.durable.tenant-1.conv-1";
        await publisher.PublishAsync(subject, "msg-1", message);
        Assert.Equal(subject, broker.Subject);
        Assert.Equal("msg-1", broker.MessageId);
        await Assert.ThrowsAsync<CommittedEnvelopeValidationException>(() => publisher.PublishAsync(subject, "other", message));
        await Assert.ThrowsAsync<CommittedEnvelopeValidationException>(() => publisher.PublishAsync(subject, "msg-1", message.Replace("conv-1", "conv-2")));
        await Assert.ThrowsAsync<CommittedEnvelopeValidationException>(() => publisher.PublishAsync(subject, "msg-1", message.Replace("\"ciphertext\":", "\"plaintext\":\"private\",\"ciphertext\":")));
        await Assert.ThrowsAsync<CommittedEnvelopeValidationException>(() => publisher.PublishAsync(subject, "msg-1", message.Replace("\"ciphertext\":", "\"content\":\"private\",\"ciphertext\":")));
        await Assert.ThrowsAsync<CommittedEnvelopeValidationException>(() => publisher.PublishAsync(subject, "msg-1", message.Replace("YQ==", "not-base64!")));
        await Assert.ThrowsAsync<CommittedEnvelopeValidationException>(() => publisher.PublishAsync("oc.v1.messaging.live.tenant-1.gw-1", "msg-1", message));
        Assert.Equal(2, broker.PublishCount);
    }

    [Fact]
    public async Task CommittedPublisher_ValidatesAndPublishesDurableReceipts()
    {
        var broker = new FakeBroker();
        var publisher = new CommittedEnvelopePublisher(broker);
        var message = Ulid.NewUlid().ToString();
        var principal = Ulid.NewUlid().ToString();
        var device = Ulid.NewUlid().ToString();
        const string subject = "oc.v1.messaging.durable.tenant-1.conv-1";
        foreach (var kind in new[] { "delivered", "read" })
        {
            var eventId = $"receipt-{message}-{device}-{kind}";
            var payload = System.Text.Json.JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                eventId,
                type = $"messaging.message.{kind}",
                conversationId = "conv-1",
                messageId = message,
                sequence = 1,
                principalId = principal,
                deviceId = device,
                occurredAt = "2026-01-01T00:00:00Z"
            });
            await publisher.PublishAsync(subject, eventId, payload);
            await Assert.ThrowsAsync<CommittedEnvelopeValidationException>(() => publisher.PublishAsync(subject, eventId, payload.Replace("\"sequence\":1", "\"sequence\":0")));
            await Assert.ThrowsAsync<CommittedEnvelopeValidationException>(() => publisher.PublishAsync(subject, eventId, payload.Replace(principal, "invalid")));
            await Assert.ThrowsAsync<CommittedEnvelopeValidationException>(() => publisher.PublishAsync(subject, eventId, payload.Replace("\"deviceId\":", "\"secret\":\"sensitive\",\"deviceId\":")));
            await Assert.ThrowsAsync<CommittedEnvelopeValidationException>(() => publisher.PublishAsync(subject, eventId, payload.Replace($"messaging.message.{kind}", $"messaging.message.{(kind == "read" ? "delivered" : "read")}")));
        }
        Assert.Equal(2, broker.PublishCount);
    }

    [Fact]
    public async Task CommittedPublisher_ValidatesCallEventsWithoutSecrets()
    {
        var broker = new FakeBroker();
        var publisher = new CommittedEnvelopePublisher(broker);
        var callId = Ulid.NewUlid().ToString();
        const string subject = "oc.v1.messaging.durable.tenant-1.conv-1";
        foreach (var (kind, state) in new[] { ("invited", "Invited"), ("accepted", "Accepted"), ("declined", "Declined"),
            ("missed", "Missed"), ("ended", "Ended"), ("ended", "Cancelled"), ("ended", "Failed") })
        {
            var eventId = $"call-{callId}-v1";
            var payload = System.Text.Json.JsonSerializer.Serialize(new
            {
                schemaVersion = 1,
                eventId,
                type = $"messaging.call.{kind}",
                conversationId = "conv-1",
                callId,
                state,
                occurredAt = "2026-01-01T00:00:00Z",
                expiresAt = "2026-01-01T00:01:00Z",
                mediaSecurityMode = "EndpointE2EE"
            });
            await publisher.PublishAsync(subject, eventId, payload);
            await Assert.ThrowsAsync<CommittedEnvelopeValidationException>(() => publisher.PublishAsync(subject, eventId, payload.Replace($"\"state\":\"{state}\"", "\"state\":\"Ringing\"")));
            await Assert.ThrowsAsync<CommittedEnvelopeValidationException>(() => publisher.PublishAsync(subject, eventId, payload.Replace("EndpointE2EE", "Unknown")));
            await Assert.ThrowsAsync<CommittedEnvelopeValidationException>(() => publisher.PublishAsync(subject, eventId, payload.Replace("\"callId\":", "\"secret\":\"sensitive\",\"callId\":")));
            await Assert.ThrowsAsync<CommittedEnvelopeValidationException>(() => publisher.PublishAsync(subject, eventId, payload.Replace("2026-01-01T00:01:00Z", "invalid")));
            var invalidEventId = $"call-{callId}-v01";
            await Assert.ThrowsAsync<CommittedEnvelopeValidationException>(() => publisher.PublishAsync(subject, invalidEventId, payload.Replace(eventId, invalidEventId)));
        }
        Assert.Equal(7, broker.PublishCount);
    }

    [Fact]
    public async Task CommittedPublisher_distinguishes_invalid_envelopes_from_broker_failures()
    {
        var publisher = new CommittedEnvelopePublisher(new FakeBroker { Fail = true });
        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.PublishAsync("oc.v1.notifications.inapp", MessageId.ToString("D"), Json));
        await Assert.ThrowsAsync<CommittedEnvelopeValidationException>(() => publisher.PublishAsync("oc.v1.notifications.inapp", MessageId.ToString("D"), Json.Replace("\"lease\":{\"leaseId\":\"123e4567-e89b-42d3-a456-426614174001\",\"fencingToken\":1}", "\"lease\":null")));
    }

    private sealed class FakeBroker : IJetStreamPublisher
    {
        public bool Fail { get; init; }
        public string? MessageId { get; private set; }
        public string? Subject { get; private set; }
        public int PublishCount { get; private set; }
        public ValueTask PublishAsync(string subject, ReadOnlyMemory<byte> payload, string messageId, CancellationToken cancellationToken)
        {
            if (Fail)
                throw new InvalidOperationException("No acknowledgement.");
            MessageId = messageId;
            Subject = subject;
            PublishCount++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeSource(OutboxEntry entry) : IOutboxRelaySource
    {
        public int MarkCount { get; private set; }
        public Task<IReadOnlyList<OutboxEntry>> GetPendingAsync(int limit, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<OutboxEntry>>([entry]);
        public Task MarkDeliveredAsync(Guid entryId, Guid leaseId, CancellationToken cancellationToken) { MarkCount++; return Task.CompletedTask; }
    }
}
