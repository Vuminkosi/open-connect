namespace OpenConnect.Transport.Nats;

/// <summary>Signals that a committed envelope failed local validation before publication.</summary>
public sealed class CommittedEnvelopeValidationException(string message, Exception innerException) : Exception(message, innerException);
