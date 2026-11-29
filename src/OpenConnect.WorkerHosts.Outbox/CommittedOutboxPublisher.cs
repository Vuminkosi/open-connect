using OpenConnect.Persistence.EFCore.Outbox;
using OpenConnect.Transport.Nats;

namespace OpenConnect.WorkerHosts.Outbox;

internal sealed class CommittedOutboxPublisher(IJetStreamPublisher broker) : ICommittedOutboxPublisher
{
    private readonly CommittedEnvelopePublisher _publisher = new(broker);

    public async Task PublishAsync(string subject, string eventId, string payload, CancellationToken ct = default)
    {
        try
        {
            await _publisher.PublishAsync(subject, eventId, payload, ct).ConfigureAwait(false);
        }
        catch (CommittedEnvelopeValidationException exception)
        {
            throw new OutboxPermanentFailureException("The committed outbox envelope is invalid.", exception);
        }
    }
}
