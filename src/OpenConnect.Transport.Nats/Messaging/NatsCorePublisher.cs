using System.Buffers;
using NATS.Client.Core;

namespace OpenConnect.Transport.Nats.Messaging;

/// <summary>Publishes ephemeral Core NATS events without a JetStream persistence acknowledgement.</summary>
public interface INatsCorePublisher
{
    /// <summary>Writes a live event to the Core NATS connection.</summary>
    ValueTask PublishAsync(string subject, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken);
}

/// <summary>Core NATS publisher using a caller-owned connection.</summary>
public sealed class NatsCorePublisher(NatsConnection connection) : INatsCorePublisher
{
    private readonly NatsConnection _connection = connection ?? throw new ArgumentNullException(nameof(connection));
    private static readonly RawBytesSerializer Serializer = new();

    /// <inheritdoc />
    public async ValueTask PublishAsync(string subject, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        MessagingNatsSubjects.ValidateSubject(subject);
        if (!subject.StartsWith(MessagingNatsSubjects.LiveSubjectPrefix + ".", StringComparison.Ordinal))
            throw new ArgumentException("Core publisher only accepts live messaging subjects.", nameof(subject));
        await _connection.PublishAsync(subject, payload, serializer: Serializer, cancellationToken: cancellationToken).ConfigureAwait(false);
        await _connection.PingAsync(cancellationToken).ConfigureAwait(false);
    }

    private sealed class RawBytesSerializer : INatsSerialize<ReadOnlyMemory<byte>>
    {
        public void Serialize(IBufferWriter<byte> writer, ReadOnlyMemory<byte> value) => writer.Write(value.Span);
    }
}
