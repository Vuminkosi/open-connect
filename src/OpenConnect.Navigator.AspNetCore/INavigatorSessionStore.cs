namespace OpenConnect.Navigator.AspNetCore;

using OpenConnect.Abstractions;
using OpenConnect.Navigator;

/// <summary>
/// Durability capability marker for the Navigator session store boundary. A durable implementation
/// must be backed by the application's operational persistence adapter, not a Navigator-owned database.
/// </summary>
/// <remarks>
/// Custom implementations only need to implement the core abstract members; state transitions, event
/// appending, tour storage, receipt persistence, and expiry eviction provide non-breaking defaults.
/// </remarks>
public interface INavigatorSessionStore
{
    /// <summary>Gets whether stored sessions and related operational state survive process restarts.</summary>
    bool IsDurable { get; }

    NavigatorSession? Get(string id, string tenant, string principal);
    NavigatorSession Create(string tenant, string principal, string clientInstance, string routeId);
    bool AddPending(string id, NavigatorCommand command, string tenant, string principal, DateTimeOffset expiresAt);
    bool ApprovePending(string id, string commandId, string digest, string tenant, string principal, DateTimeOffset now);
    NavigatorCommand? ConsumeApproved(string id, string commandId, string tenant, string principal, DateTimeOffset now);
    CommandGrant? IssueGrant(string id, NavigatorCommand command, string tenant, string principal, NavigatorRegisteredTarget target, DateTimeOffset now);
    bool Execute(string id, NavigatorCommand command, CommandGrant grant, DateTimeOffset now);
    IReadOnlyList<NavigatorEvent> Events(string id, long after);

    /// <summary>Returns session events scoped to the owning tenant and principal.</summary>
    IReadOnlyList<NavigatorEvent> Events(string id, string tenant, string principal, long after) => Events(id, after);

    /// <summary>Transitions a session using the core <see cref="OpenConnect.Navigator.NavigatorSession"/> state machine.</summary>
    bool TransitionState(string id, string tenant, string principal, NavigatorSessionState nextState, DateTimeOffset now) => true;

    /// <summary>Appends a privacy-safe event to the session event stream.</summary>
    bool AppendEvent(string id, string tenant, string principal, NavigatorEvent value) => false;

    /// <summary>Returns the next monotonic event sequence number for a session.</summary>
    long NextEventSequence(string id, string tenant, string principal) => Events(id, 0).Count + 1;

    /// <summary>Stores an accepted tour plan against the owning session.</summary>
    bool AcceptTour(string id, string tenant, string principal, NavigatorTourPlan plan, DateTimeOffset now) => true;

    /// <summary>Returns accepted tour plans for the owning session.</summary>
    IReadOnlyList<NavigatorTourPlan> GetTours(string id, string tenant, string principal) => [];

    /// <summary>Looks up a previously persisted receipt by tenant, principal, and idempotency key.</summary>
    NavigatorExecutionReceipt? GetReceipt(string tenant, string principal, string idempotencyKey, DateTimeOffset now) => null;

    /// <summary>Persists a command execution receipt (atomically consuming any pending approval when backed by a durable store).</summary>
    NavigatorExecutionReceipt? SaveReceipt(string id, string tenant, string principal, NavigatorCommand command, CommandGrant grant, DateTimeOffset now) =>
        new(Ulid.NewUlid().ToString(), command.CommandId, id, principal, tenant, grant.ArgsHash, "succeeded", now, command.IdempotencyKey);

    /// <summary>Evicts expired or consumed in-memory operational entries.</summary>
    void EvictExpired(DateTimeOffset now) { }
}

/// <summary>A session view returned by a session-store implementation.</summary>
public sealed record NavigatorSession(string Id, string Tenant, string Principal, string ClientInstance, string RouteId)
{
    public NavigatorSessionState State { get; init; } = NavigatorSessionState.Created;
    public long Revision { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
}

/// <summary>A persisted execution receipt returned by a Navigator session store.</summary>
public sealed record NavigatorExecutionReceipt(
    string ReceiptId,
    string CommandId,
    string SessionId,
    string PrincipalId,
    string TenantId,
    string ArgumentsHash,
    string Outcome,
    DateTimeOffset IssuedAt,
    string IdempotencyKey);
