using System.Runtime.CompilerServices;
using System.Text.Json;
using OpenConnect.Abstractions;

namespace OpenConnect.Transport.Nats.AgentEvents;

/// <summary>Broker delivery metadata and explicit settlement for a v2 pull-consumer message.</summary>
public interface IAgentEventDeliveryV2
{
    ReadOnlyMemory<byte> Data { get; }
    bool Redelivered { get; }
    ValueTask AckAsync(CancellationToken cancellationToken);
    ValueTask NakAsync(string? reason, CancellationToken cancellationToken);
}

/// <summary>Broker boundary for durable v2 JetStream pull consumption.</summary>
public interface IAgentEventJetStreamV2
{
    IAsyncEnumerable<IAgentEventDeliveryV2> FetchAsync(
        string consumerName,
        IReadOnlyCollection<string> eventTypes,
        int batchSize,
        CancellationToken cancellationToken);
}

/// <summary>Durable pull subscription with caller-controlled ACK and NAK settlement.</summary>
public sealed class JetStreamAgentEventSubscriptionV2 : IAgentEventSubscriptionV2
{
    private static readonly string[] DefaultEventTypes =
        ["task.completed", "agent.memory.candidate", "agent.execution.summarized"];
    private readonly IAgentEventJetStreamV2 _jetStream;
    private readonly int _batchSize;
    private readonly Func<ReadOnlyMemory<byte>, string, CancellationToken, ValueTask>? _deadLetterAsync;

    public JetStreamAgentEventSubscriptionV2(IAgentEventJetStreamV2 jetStream)
        : this(jetStream, 32, deadLetterAsync: null)
    {
    }

    public JetStreamAgentEventSubscriptionV2(IAgentEventJetStreamV2 jetStream, int batchSize)
        : this(jetStream, batchSize, deadLetterAsync: null)
    {
    }

    public JetStreamAgentEventSubscriptionV2(
        IAgentEventJetStreamV2 jetStream,
        int batchSize,
        Func<ReadOnlyMemory<byte>, string, CancellationToken, ValueTask>? deadLetterAsync)
    {
        _jetStream = jetStream ?? throw new ArgumentNullException(nameof(jetStream));
        _batchSize = batchSize;
        _deadLetterAsync = deadLetterAsync;
    }

    public async IAsyncEnumerable<CommittedEventDelivery> SubscribeAsync(
        AgentEventSubscriptionOptions options,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.ConsumerName);
        if (options.MaxDeliver < 1)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxDeliver must be positive.");
        if (_batchSize < 1)
            throw new InvalidOperationException("Batch size must be positive.");
        var types = options.EventTypes is { Length: > 0 } ? options.EventTypes : DefaultEventTypes;
        if (types.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Event types cannot be empty.", nameof(options));

        await foreach (var delivery in _jetStream.FetchAsync(options.ConsumerName, types, _batchSize, cancellationToken)
                           .WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            CommittedAgentEvent? value;
            string? poisonReason = null;
            try
            {
                value = JsonSerializer.Deserialize<CommittedAgentEvent>(delivery.Data.Span);
                if (value is null)
                    poisonReason = "Event payload is empty.";
                else if (value.EventId == Guid.Empty || string.IsNullOrWhiteSpace(value.EventType))
                    poisonReason = "Event identity and type are required.";
            }
            catch (JsonException)
            {
                value = null;
                poisonReason = "Malformed event JSON payload.";
            }

            if (poisonReason is not null || value is null)
            {
                var reason = poisonReason ?? "Malformed event payload.";
                if (_deadLetterAsync is not null)
                    await _deadLetterAsync(delivery.Data, reason, CancellationToken.None).ConfigureAwait(false);

                if (delivery is ITerminatableAgentEventDelivery terminatable)
                    await terminatable.TermAsync(reason, CancellationToken.None).ConfigureAwait(false);
                else if (_deadLetterAsync is not null)
                    await delivery.AckAsync(CancellationToken.None).ConfigureAwait(false);
                else
                    await delivery.NakAsync(reason, CancellationToken.None).ConfigureAwait(false);

                continue;
            }

            if (!types.Contains(value.EventType, StringComparer.Ordinal))
            {
                await delivery.AckAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            var settled = 0;
            async ValueTask Ack(CancellationToken token)
            {
                if (Interlocked.CompareExchange(ref settled, 1, 0) == 0)
                    await delivery.AckAsync(token).ConfigureAwait(false);
            }

            async ValueTask Nak(string? reason, CancellationToken token)
            {
                if (Interlocked.CompareExchange(ref settled, 1, 0) == 0)
                    await delivery.NakAsync(reason, token).ConfigureAwait(false);
            }

            yield return new CommittedEventDelivery(value, Ack, Nak, delivery.Redelivered);
        }
    }
}
