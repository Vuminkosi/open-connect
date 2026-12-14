namespace OpenConnect.Abstractions;

/// <summary>Persists task output only while the scoped task is still running.</summary>
public interface IConditionalTaskEventJournal
{
    /// <summary>Atomically checks task ownership and state and appends the event.</summary>
    /// <returns>False when the task is no longer running or does not belong to the scope.</returns>
    Task<bool> AppendIfRunningAsync(EventRecord @event, TenantId tenantId, PrincipalId principalId,
        CancellationToken cancellationToken = default);
}
