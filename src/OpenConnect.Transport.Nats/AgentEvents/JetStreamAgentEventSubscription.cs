using System.Runtime.CompilerServices;
using System.Text.Json;
using OpenConnect.Abstractions;

namespace OpenConnect.Transport.Nats.AgentEvents;

/// <summary>A received JetStream message with explicit settlement operations.</summary>
public interface IAgentEventDelivery
{
    ReadOnlyMemory<byte> Data { get; }
    ValueTask AckAsync(CancellationToken cancellationToken);
    ValueTask NakAsync(CancellationToken cancellationToken);
}

/// <summary>Optional capability for deliveries that support JetStream terminal acknowledgement (AckTerm) for poison/malformed messages.</summary>
public interface ITerminatableAgentEventDelivery
{
    ValueTask TermAsync(string? reason, CancellationToken cancellationToken);
}

/// <summary>Broker boundary implemented by the JetStream pull-consumer adapter.</summary>
public interface IAgentEventJetStream
{
    IAsyncEnumerable<IAgentEventDelivery> FetchAsync(string consumerName, IReadOnlyCollection<string> eventTypes, int batchSize, CancellationToken cancellationToken);
}

/// <summary>Durable, at-least-once event subscription. Advancing the stream settles the prior item as successful.</summary>
public sealed class JetStreamAgentEventSubscription : IAgentEventSubscription
{
    private static readonly string[] DefaultEventTypes = ["task.completed", "agent.memory.candidate", "agent.execution.summarized"];
    private readonly IAgentEventJetStream _jetStream;
    private readonly int _batchSize;
    private readonly Func<ReadOnlyMemory<byte>, string, CancellationToken, ValueTask>? _deadLetterAsync;

    public JetStreamAgentEventSubscription(IAgentEventJetStream jetStream)
        : this(jetStream, 32, deadLetterAsync: null)
    {
    }

    public JetStreamAgentEventSubscription(IAgentEventJetStream jetStream, int batchSize)
        : this(jetStream, batchSize, deadLetterAsync: null)
    {
    }

    public JetStreamAgentEventSubscription(
        IAgentEventJetStream jetStream,
        int batchSize,
        Func<ReadOnlyMemory<byte>, string, CancellationToken, ValueTask>? deadLetterAsync)
    {
        _jetStream = jetStream ?? throw new ArgumentNullException(nameof(jetStream));
        _batchSize = batchSize;
        _deadLetterAsync = deadLetterAsync;
    }

    public async IAsyncEnumerable<CommittedAgentEvent> SubscribeAsync(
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
                    await delivery.NakAsync(CancellationToken.None).ConfigureAwait(false);

                continue;
            }

            if (!types.Contains(value.EventType, StringComparer.Ordinal))
            {
                await delivery.AckAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            // Consumer completion is represented by requesting the next item. If it fails or stops
            // enumeration before advancing, finally NAKs so JetStream redelivers this event
            // (at-least-once semantics). If AckAsync itself fails after consumer processing, do not
            // double-settle via NAK.
            var settled = false;
            var ackAttempted = false;
            try
            {
                yield return value;
                ackAttempted = true;
                await delivery.AckAsync(cancellationToken).ConfigureAwait(false);
                settled = true;
            }
            finally
            {
                if (!settled && !ackAttempted)
                    await delivery.NakAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }
}
