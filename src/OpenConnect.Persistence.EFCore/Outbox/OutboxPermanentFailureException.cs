namespace OpenConnect.Persistence.EFCore.Outbox;

/// <summary>Signals that a committed outbox entry cannot be delivered without intervention.</summary>
public sealed class OutboxPermanentFailureException(string message, Exception innerException) : Exception(message, innerException);
