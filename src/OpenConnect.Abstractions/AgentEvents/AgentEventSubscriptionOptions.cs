namespace OpenConnect.Abstractions;

/// <summary>
/// Options identifying a named consumer, the event types it subscribes to, and delivery bounds.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="MaxDeliver"/> configures the maximum number of delivery attempts before a repeatedly
/// failing message is treated as poison / dead-lettered (default <c>5</c>).
/// </para>
/// <para>
/// Undecodable or structurally invalid payloads (invalid JSON, empty payload, empty <c>EventId</c>,
/// or blank <c>EventType</c>) are terminated (when the delivery supports termination) or dead-lettered
/// and skipped so the subscription continues delivering subsequent valid events.
/// </para>
/// </remarks>
public sealed record AgentEventSubscriptionOptions(string ConsumerName, string[] EventTypes)
{
    /// <summary>
    /// Maximum number of delivery attempts before a message is considered poison / dead-lettered.
    /// Defaults to <c>5</c>. Must be greater than zero.
    /// </summary>
    public int MaxDeliver { get; init; } = 5;
}
