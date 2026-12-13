using System.Security.Cryptography;
using System.Text.Json;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;

namespace OpenConnect.IMessaging;

/// <summary>
/// Consumes inbound messaging events from the private worker or durable NATS stream with
/// bounded event-ID deduplication so duplicate deliveries never trigger duplicate side effects.
/// </summary>
public sealed class WorkerEventConsumer : IMessagingEventDispatcher
{
    public const int DefaultMaxDedupEntries = 10_000;

    private static readonly TimeSpan Retention = TimeSpan.FromHours(1);
    private readonly object _sync = new();
    private readonly Dictionary<string, (byte[] Digest, DateTimeOffset? Expires)> _processedEvents = new(StringComparer.Ordinal);
    private readonly Queue<(string Key, DateTimeOffset Expires)> _completed = new();
    private readonly Func<MessagingEventEnvelope, CancellationToken, ValueTask>? _handler;
    private readonly int _maxDedupEntries;
    private readonly TimeProvider _timeProvider;

    public WorkerEventConsumer(
        Func<MessagingEventEnvelope, CancellationToken, ValueTask>? handler = null,
        int maxDedupEntries = DefaultMaxDedupEntries,
        TimeProvider? timeProvider = null)
    {
        if (maxDedupEntries < 1)
            throw new ArgumentOutOfRangeException(nameof(maxDedupEntries));
        _handler = handler;
        _maxDedupEntries = maxDedupEntries;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Validates and dispatches an event envelope at most once per <c>(tenantId, eventId)</c>.
    /// Returns <see langword="true"/> if newly processed, <see langword="false"/> if deduplicated.
    /// </summary>
    public async ValueTask<bool> DispatchAsync(
        MessagingEventEnvelope envelope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (envelope.SchemaVersion != 1)
            throw new MessagingDomainException(ErrorCodes.InvalidRequest, "Unsupported messaging event schemaVersion.", 400);
        if (envelope.TenantId.Value == default || string.IsNullOrWhiteSpace(envelope.EventId) ||
            string.IsNullOrWhiteSpace(envelope.Type) || string.IsNullOrWhiteSpace(envelope.Cursor))
        {
            throw new MessagingDomainException(ErrorCodes.InvalidRequest, "Messaging event envelope is missing required fields.", 400);
        }

        if (_handler is null)
            throw new InvalidOperationException("Messaging event handler is unavailable.");
        var dedupKey = $"{envelope.TenantId.Value}:{envelope.EventId}";
        var serialized = JsonSerializer.SerializeToUtf8Bytes(new
        {
            envelope.SchemaVersion,
            envelope.EventId,
            envelope.Type,
            TenantId = envelope.TenantId.Value.ToString(),
            ConversationId = envelope.ConversationId?.Value.ToString(),
            envelope.Sequence,
            envelope.Cursor,
            envelope.OccurredAt,
            envelope.PayloadJson,
            envelope.CorrelationId
        });
        byte[] digest;
        try
        { digest = SHA256.HashData(serialized); }
        finally { CryptographicOperations.ZeroMemory(serialized); }
        lock (_sync)
        {
            TrimExpired();
            if (_processedEvents.TryGetValue(dedupKey, out var existing))
            {
                if (!CryptographicOperations.FixedTimeEquals(existing.Digest, digest))
                    throw new MessagingDomainException(ErrorCodes.Conflict, "Messaging event identifier is bound to different content.", 409);
                if (existing.Expires is null)
                    throw new InvalidOperationException("Messaging event delivery is in flight; retry later.");
                return false;
            }
            if (_processedEvents.Count >= _maxDedupEntries)
                throw new InvalidOperationException("Messaging event deduplication capacity is exhausted.");
            _processedEvents.Add(dedupKey, (digest, null));
        }

        try
        {
            await _handler(envelope, cancellationToken).ConfigureAwait(false);
            lock (_sync)
            {
                var expires = _timeProvider.GetUtcNow() + Retention;
                _processedEvents[dedupKey] = (digest, expires);
                _completed.Enqueue((dedupKey, expires));
            }
            return true;
        }
        catch
        {
            lock (_sync)
                _processedEvents.Remove(dedupKey);
            throw;
        }
    }

    private void TrimExpired()
    {
        var now = _timeProvider.GetUtcNow();
        while (_completed.TryPeek(out var item) && item.Expires <= now)
        {
            _completed.Dequeue();
            if (_processedEvents.TryGetValue(item.Key, out var entry) && entry.Expires == item.Expires)
                _processedEvents.Remove(item.Key);
        }
    }
}
