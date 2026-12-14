namespace OpenConnect.Abstractions.Persistence;

/// <summary>Provider-independent storage contract for session state.</summary>
public interface ISessionStore
{
    /// <summary>Gets a session only when its tenant and principal match.</summary>
    Task<SessionRecord?> GetAsync(SessionId sessionId, TenantId tenantId, PrincipalId principalId, CancellationToken ct = default);

    /// <summary>
    /// Creates or updates a session record within its tenant and principal scope, returning the persisted state.
    /// Stored versions are monotonic: attempting to regress <see cref="SessionRecord.Version"/> below the persisted
    /// version or colliding on a create/cross-scope identifier throws <see cref="InvalidOperationException"/> with
    /// <see cref="ErrorCodes.Conflict"/>; a concurrent update race throws <see cref="InvalidOperationException"/>
    /// with <see cref="ErrorCodes.EfConcurrencyConflict"/>.
    /// </summary>
    Task<SessionRecord> UpsertAsync(SessionRecord record, CancellationToken ct = default);
}
