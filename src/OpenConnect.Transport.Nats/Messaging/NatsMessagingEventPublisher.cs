using System.Security.Cryptography;
using System.Text.Json;
using OpenConnect.Abstractions.Messaging;

namespace OpenConnect.Transport.Nats.Messaging;

/// <summary>
/// Publishes validated, ciphertext-only messaging event envelopes to NATS with bounded event-ID
/// deduplication and fail-closed subject/payload inspection.
/// </summary>
public sealed class NatsMessagingEventPublisher : IMessagingEventDispatcher
{
    private static readonly HashSet<string> ForbiddenPlaintextProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "plaintext",
        "body",
        "text",
        "messageText",
        "prompt",
        "accessToken",
        "refreshToken",
        "privateKey",
        "pushToken",
        "secret"
    };

    private static readonly JsonSerializerOptions JsonOptions = OpenConnectMessagingJson.CreateOptions();
    private static readonly TimeSpan DedupRetention = TimeSpan.FromHours(1);
    private readonly IJetStreamPublisher _publisher;
    private readonly INatsCorePublisher? _livePublisher;
    private readonly int _maxEventBytes;
    private readonly int _dedupCapacity;
    private readonly string? _liveGatewayId;
    private readonly object _dedupLock = new();
    private readonly Dictionary<string, (byte[] Digest, DateTimeOffset? Expires)> _seenEventIds = new(StringComparer.Ordinal);
    private readonly Queue<(string Key, DateTimeOffset Expires)> _seenOrder = new();

    public NatsMessagingEventPublisher(
        IJetStreamPublisher publisher,
        int maxEventBytes = 64 * 1024,
        int dedupCapacity = 4096,
        string? liveGatewayId = null)
    {
        ArgumentNullException.ThrowIfNull(publisher);
        if (maxEventBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxEventBytes), "Maximum event size must be positive.");
        if (dedupCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(dedupCapacity), "Deduplication capacity must be positive.");
        if (liveGatewayId is not null)
            MessagingNatsSubjects.ValidateOpaqueToken(liveGatewayId, nameof(liveGatewayId));

        _publisher = publisher;
        _maxEventBytes = maxEventBytes;
        _dedupCapacity = dedupCapacity;
        _liveGatewayId = liveGatewayId;
    }

    /// <summary>Creates a publisher with separate durable and live transports and default limits.</summary>
    public NatsMessagingEventPublisher(IJetStreamPublisher publisher, INatsCorePublisher livePublisher)
        : this(publisher, livePublisher, 64 * 1024, 4096, null)
    {
    }

    /// <summary>Creates a publisher with a default live gateway and separate durable and live transports.</summary>
    public NatsMessagingEventPublisher(IJetStreamPublisher publisher, INatsCorePublisher livePublisher, string liveGatewayId)
        : this(publisher, livePublisher, 64 * 1024, 4096, liveGatewayId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(liveGatewayId);
    }

    /// <summary>Creates a publisher with a separate Core NATS transport for ephemeral live events.</summary>
    private NatsMessagingEventPublisher(
        IJetStreamPublisher publisher,
        INatsCorePublisher livePublisher,
        int maxEventBytes,
        int dedupCapacity,
        string? liveGatewayId)
        : this(publisher, maxEventBytes, dedupCapacity, liveGatewayId)
    {
        ArgumentNullException.ThrowIfNull(livePublisher);
        _livePublisher = livePublisher;
    }

    public async ValueTask<bool> DispatchAsync(
        MessagingEventEnvelope envelope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ValidateEnvelope(envelope);

        string subject;
        if (envelope.ConversationId.HasValue)
        {
            subject = MessagingNatsSubjects.DurableConversation(envelope.TenantId, envelope.ConversationId.Value);
        }
        else if (_liveGatewayId is not null)
        {
            subject = MessagingNatsSubjects.LiveGateway(envelope.TenantId, _liveGatewayId);
        }
        else
        {
            throw new ArgumentException(
                "Envelope without a ConversationId requires a configured liveGatewayId for routing.",
                nameof(envelope));
        }

        return await PublishCoreAsync(subject, envelope, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<bool> PublishLiveAsync(
        MessagingEventEnvelope envelope,
        string gatewayId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        ValidateEnvelope(envelope);
        var subject = MessagingNatsSubjects.LiveGateway(envelope.TenantId, gatewayId);
        return PublishCoreAsync(subject, envelope, cancellationToken);
    }

    private async ValueTask<bool> PublishCoreAsync(
        string subject,
        MessagingEventEnvelope envelope,
        CancellationToken cancellationToken)
    {
        MessagingNatsSubjects.ValidateSubject(subject);
        var isLive = subject.StartsWith(MessagingNatsSubjects.LiveSubjectPrefix + ".", StringComparison.Ordinal);
        if (isLive && _livePublisher is null)
            throw new InvalidOperationException("Core NATS live publication is not configured.");

        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, JsonOptions);
        try
        {
            if (bytes.Length > _maxEventBytes)
                throw new ArgumentOutOfRangeException(nameof(envelope), $"Serialized event exceeds maximum size of {_maxEventBytes} bytes.");

            var dedupKey = $"{subject}:{envelope.EventId}";
            var digest = SHA256.HashData(bytes);
            lock (_dedupLock)
            {
                TrimExpired();
                if (_seenEventIds.TryGetValue(dedupKey, out var existing))
                {
                    if (!CryptographicOperations.FixedTimeEquals(existing.Digest, digest))
                        throw new InvalidOperationException("Messaging event identifier is bound to different content.");
                    if (existing.Expires is null)
                        throw new InvalidOperationException("Messaging event publication is in flight; retry later.");
                    return false;
                }
                if (_seenEventIds.Count >= _dedupCapacity)
                    throw new InvalidOperationException("Messaging event deduplication capacity is exhausted.");
                _seenEventIds.Add(dedupKey, (digest, null));
            }

            try
            {
                if (isLive)
                    await _livePublisher!.PublishAsync(subject, bytes, cancellationToken).ConfigureAwait(false);
                else
                    await _publisher.PublishAsync(subject, bytes, envelope.EventId, cancellationToken).ConfigureAwait(false);
                lock (_dedupLock)
                {
                    var expires = DateTimeOffset.UtcNow + DedupRetention;
                    _seenEventIds[dedupKey] = (digest, expires);
                    _seenOrder.Enqueue((dedupKey, expires));
                }
                return true;
            }
            catch
            {
                lock (_dedupLock)
                    _seenEventIds.Remove(dedupKey);
                throw;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private void TrimExpired()
    {
        var now = DateTimeOffset.UtcNow;
        while (_seenOrder.TryPeek(out var entry) && entry.Expires <= now)
        {
            _seenOrder.Dequeue();
            if (_seenEventIds.TryGetValue(entry.Key, out var current) && current.Expires == entry.Expires)
                _seenEventIds.Remove(entry.Key);
        }
    }

    private static void ValidateEnvelope(MessagingEventEnvelope envelope)
    {
        if (envelope.SchemaVersion < 1)
            throw new ArgumentOutOfRangeException(nameof(envelope), "SchemaVersion must be at least 1.");

        MessagingNatsSubjects.ValidateOpaqueToken(envelope.EventId, nameof(envelope.EventId));

        if (string.IsNullOrWhiteSpace(envelope.Type) ||
            !envelope.Type.StartsWith("messaging.", StringComparison.Ordinal))
        {
            throw new ArgumentException("Messaging event type must start with 'messaging.'.", nameof(envelope));
        }

        if (envelope.TenantId.Value == default)
            throw new ArgumentException("TenantId must not be empty.", nameof(envelope));

        if (string.IsNullOrWhiteSpace(envelope.PayloadJson))
            throw new ArgumentException("PayloadJson must not be null or empty.", nameof(envelope));

        using var doc = JsonDocument.Parse(envelope.PayloadJson);
        RejectForbiddenPlaintextFields(doc.RootElement);
    }

    private static void RejectForbiddenPlaintextFields(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in element.EnumerateObject())
                {
                    if (ForbiddenPlaintextProperties.Contains(prop.Name))
                        throw new JsonException($"Forbidden plaintext or secret field '{prop.Name}' is not permitted in NATS messaging events.");
                    RejectForbiddenPlaintextFields(prop.Value);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    RejectForbiddenPlaintextFields(item);
                }
                break;
        }
    }
}
