using System.Collections.Concurrent;
using OpenConnect.Abstractions;
using OpenConnect.Navigator;

namespace OpenConnect.Navigator.AspNetCore;

/// <summary>
/// Process-local tenant/principal scoped Navigator state. This store is for development and tests only;
/// all state is lost when the process exits or a new store instance is created. Production hosts must
/// register a durable operational persistence adapter instead.
/// </summary>
public sealed class NavigatorMemoryStore : INavigatorSessionStore
{
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _sessionTtl;
    private readonly TimeSpan _receiptTtl = TimeSpan.FromHours(1);

    public NavigatorMemoryStore() : this(TimeProvider.System, TimeSpan.FromHours(1)) { }

    public NavigatorMemoryStore(TimeProvider timeProvider, TimeSpan? sessionTtl = null)
    {
        _timeProvider = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        var ttl = sessionTtl ?? TimeSpan.FromHours(1);
        if (ttl <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(sessionTtl), "Session TTL must be positive.");
        _sessionTtl = ttl;
    }

    /// <inheritdoc />
    public bool IsDurable => false;

    NavigatorSession? INavigatorSessionStore.Get(string id, string tenant, string principal) =>
        Get(id, tenant, principal) is { } session ? ToPublicSession(session) : null;
    NavigatorSession INavigatorSessionStore.Create(string tenant, string principal, string clientInstance, string routeId) =>
        ToPublicSession(Create(tenant, principal, clientInstance, routeId));
    bool INavigatorSessionStore.AddPending(string id, NavigatorCommand command, string tenant, string principal, DateTimeOffset expiresAt) => AddPending(id, command, tenant, principal, expiresAt);
    bool INavigatorSessionStore.ApprovePending(string id, string commandId, string digest, string tenant, string principal, DateTimeOffset now) => ApprovePending(id, commandId, digest, tenant, principal, now);
    NavigatorCommand? INavigatorSessionStore.ConsumeApproved(string id, string commandId, string tenant, string principal, DateTimeOffset now) => ConsumeApproved(id, commandId, tenant, principal, now);
    CommandGrant? INavigatorSessionStore.IssueGrant(string id, NavigatorCommand command, string tenant, string principal, NavigatorRegisteredTarget target, DateTimeOffset now) => IssueGrant(id, command, tenant, principal, target, now);
    bool INavigatorSessionStore.Execute(string id, NavigatorCommand command, CommandGrant grant, DateTimeOffset now) => Execute(id, command, grant, now);
    IReadOnlyList<NavigatorEvent> INavigatorSessionStore.Events(string id, long after) => Events(id, after);
    bool INavigatorSessionStore.TransitionState(string id, string tenant, string principal, NavigatorSessionState nextState, DateTimeOffset now) => TransitionState(id, tenant, principal, nextState, now);
    bool INavigatorSessionStore.AppendEvent(string id, string tenant, string principal, NavigatorEvent value) => Get(id, tenant, principal) is not null && AppendEvent(id, value);
    long INavigatorSessionStore.NextEventSequence(string id, string tenant, string principal) => NextEventSequence(id, tenant, principal);
    bool INavigatorSessionStore.AcceptTour(string id, string tenant, string principal, NavigatorTourPlan plan, DateTimeOffset now) => AcceptTour(id, tenant, principal, plan, now);
    IReadOnlyList<NavigatorTourPlan> INavigatorSessionStore.GetTours(string id, string tenant, string principal) => GetTours(id, tenant, principal);
    NavigatorExecutionReceipt? INavigatorSessionStore.GetReceipt(string tenant, string principal, string idempotencyKey, DateTimeOffset now) => GetReceipt(tenant, principal, idempotencyKey, now);
    NavigatorExecutionReceipt? INavigatorSessionStore.SaveReceipt(string id, string tenant, string principal, NavigatorCommand command, CommandGrant grant, DateTimeOffset now) => SaveReceipt(id, tenant, principal, command, grant, now);
    void INavigatorSessionStore.EvictExpired(DateTimeOffset now) => EvictExpired(now);

    private static NavigatorSession ToPublicSession(SessionEntry session)
    {
        lock (session.Gate)
        {
            return new NavigatorSession(session.Id, session.Tenant, session.Principal, session.ClientInstance, session.RouteId)
            {
                State = session.StateMachine.State,
                Revision = session.StateMachine.Revision,
                ExpiresAt = session.ExpiresAt
            };
        }
    }

    private readonly ConcurrentDictionary<string, SessionEntry> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, NavigatorApproval> _approvals = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingCommand> _pendingCommands = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Tenant, string Principal, string IdempotencyKey), StoredReceipt> _receipts = new();

    internal int PendingCommandCount => _pendingCommands.Count;
    internal int ReceiptCount => _receipts.Count;

    internal bool AddPending(string id, NavigatorCommand command, string tenant, string principal, DateTimeOffset expiresAt)
    {
        var now = _timeProvider.GetUtcNow();
        EvictExpired(now);
        if (Get(id, tenant, principal) is null || command.NavigatorSessionId != id || string.IsNullOrWhiteSpace(command.CommandId))
            return false;
        var key = $"{id}:{command.CommandId}";
        return _pendingCommands.TryAdd(key, new PendingCommand(command, tenant, principal, CommandGrant.ComputeArgsHash(command.Args), expiresAt));
    }

    internal bool ApprovePending(string id, string commandId, string digest, string tenant, string principal, DateTimeOffset now)
    {
        EvictExpired(now);
        var key = $"{id}:{commandId}";
        if (!_pendingCommands.TryGetValue(key, out var pending))
            return false;
        lock (pending.Gate)
        {
            if (pending.Consumed || pending.ExpiresAt <= now)
            {
                _pendingCommands.TryRemove(key, out _);
                return false;
            }
            if (pending.Tenant != tenant || pending.Principal != principal || !DigestMatches(pending.ArgsHash, digest))
                return false;
            pending.Approved = true;
            pending.ApprovalId ??= Ulid.NewUlid().ToString();
            pending.ExpiresAt = now.AddMinutes(5);
            return true;
        }
    }

    internal NavigatorCommand? ConsumeApproved(string id, string commandId, string tenant, string principal, DateTimeOffset now)
    {
        EvictExpired(now);
        var key = $"{id}:{commandId}";
        if (!_pendingCommands.TryGetValue(key, out var pending))
            return null;
        lock (pending.Gate)
        {
            if (pending.Consumed || pending.ExpiresAt <= now)
            {
                _pendingCommands.TryRemove(key, out _);
                return null;
            }
            if (!pending.Approved || pending.Tenant != tenant || pending.Principal != principal)
                return null;
            pending.Consumed = true;
            _pendingCommands.TryRemove(key, out _);
            return pending.Command;
        }
    }

    private static bool DigestMatches(string expected, string actual)
    {
        try
        { return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expected), Convert.FromHexString(actual)); }
        catch (FormatException) { return false; }
    }

    private sealed class PendingCommand(NavigatorCommand command, string tenant, string principal, string argsHash, DateTimeOffset expiresAt)
    {
        internal object Gate { get; } = new();
        internal NavigatorCommand Command { get; } = command;
        internal string Tenant { get; } = tenant;
        internal string Principal { get; } = principal;
        internal string ArgsHash { get; } = argsHash;
        internal DateTimeOffset ExpiresAt { get; set; } = expiresAt;
        internal string? ApprovalId { get; set; }
        internal bool Approved { get; set; }
        internal bool Consumed { get; set; }
    }

    private sealed record StoredReceipt(NavigatorExecutionReceipt Receipt, DateTimeOffset ExpiresAt);

    internal SessionEntry? Get(string id, string tenant, string principal)
    {
        if (!_sessions.TryGetValue(id, out var item) || item.Tenant != tenant || item.Principal != principal)
            return null;
        CheckExpiry(item, _timeProvider.GetUtcNow());
        return item;
    }

    internal SessionEntry Create(string tenant, string principal, string clientInstance, string routeId)
    {
        var id = Ulid.NewUlid().ToString();
        var now = _timeProvider.GetUtcNow();
        var item = new SessionEntry(id, tenant, principal, clientInstance, routeId, now.Add(_sessionTtl));
        _sessions[id] = item;
        return item;
    }

    internal bool TransitionState(string id, string tenant, string principal, NavigatorSessionState nextState, DateTimeOffset now)
    {
        var session = Get(id, tenant, principal);
        if (session is null)
            return false;
        var currentTime = _timeProvider.GetUtcNow();
        lock (session.Gate)
        {
            CheckExpiryLocked(session, currentTime);
            var current = session.StateMachine.State;
            if (current == nextState)
                return true;
            try
            {
                if (nextState == NavigatorSessionState.Running)
                {
                    if (current is NavigatorSessionState.Created or NavigatorSessionState.Pairing)
                        session.StateMachine.TransitionTo(NavigatorSessionState.Ready);
                    session.StateMachine.TransitionTo(NavigatorSessionState.Running);
                    return true;
                }
                if (nextState == NavigatorSessionState.AwaitingApproval)
                {
                    if (current is NavigatorSessionState.Created or NavigatorSessionState.Pairing)
                        session.StateMachine.TransitionTo(NavigatorSessionState.Ready);
                    if (session.StateMachine.State is NavigatorSessionState.Ready or NavigatorSessionState.Paused)
                        session.StateMachine.TransitionTo(NavigatorSessionState.Running);
                    session.StateMachine.TransitionTo(NavigatorSessionState.AwaitingApproval);
                    return true;
                }
                session.StateMachine.TransitionTo(nextState);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }
    }

    internal bool AcceptTour(string id, string tenant, string principal, NavigatorTourPlan plan, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var session = Get(id, tenant, principal);
        if (session is null)
            return false;
        var currentTime = _timeProvider.GetUtcNow();
        lock (session.Gate)
        {
            CheckExpiryLocked(session, currentTime);
            if (IsTerminal(session.StateMachine.State))
                return false;
            session.Tours.Add(plan);
            return true;
        }
    }

    internal IReadOnlyList<NavigatorTourPlan> GetTours(string id, string tenant, string principal)
    {
        var session = Get(id, tenant, principal);
        if (session is null)
            return [];
        lock (session.Gate)
            return session.Tours.ToArray();
    }

    internal NavigatorExecutionReceipt? GetReceipt(string tenant, string principal, string idempotencyKey, DateTimeOffset now)
    {
        EvictExpired(now);
        if (!_receipts.TryGetValue((tenant, principal, idempotencyKey), out var stored))
            return null;
        if (stored.ExpiresAt <= now)
        {
            _receipts.TryRemove((tenant, principal, idempotencyKey), out _);
            return null;
        }
        return stored.Receipt;
    }

    internal NavigatorExecutionReceipt? SaveReceipt(string id, string tenant, string principal, NavigatorCommand command, CommandGrant grant, DateTimeOffset now)
    {
        EvictExpired(now);
        var key = (tenant, principal, command.IdempotencyKey);
        if (_receipts.TryGetValue(key, out var existing))
        {
            if (existing.ExpiresAt > now)
            {
                return existing.Receipt.CommandId == command.CommandId && existing.Receipt.ArgumentsHash == grant.ArgsHash
                    ? existing.Receipt
                    : null;
            }
            _receipts.TryRemove(key, out _);
        }
        var receipt = new NavigatorExecutionReceipt(
            Ulid.NewUlid().ToString(),
            command.CommandId,
            id,
            principal,
            tenant,
            grant.ArgsHash,
            "succeeded",
            now,
            command.IdempotencyKey);
        _receipts[key] = new StoredReceipt(receipt, now.Add(_receiptTtl));
        return receipt;
    }

    internal IReadOnlyList<NavigatorEvent> Events(string id, long after)
    {
        var entry = GetAny(id);
        if (entry is null)
            return [];
        lock (entry.Gate)
            return entry.Events.Where(e => e.Sequence > after).ToArray();
    }

    internal long NextEventSequence(string id, string tenant, string principal)
    {
        var entry = Get(id, tenant, principal);
        if (entry is null)
            return 1;
        lock (entry.Gate)
            return entry.Events.Count == 0 ? 1 : entry.Events[^1].Sequence + 1;
    }

    internal bool AppendEvent(string id, NavigatorEvent value)
    {
        if (!NavigatorEventTypes.IsSafe(value) || value.SessionId != id)
            return false;
        var entry = GetAny(id);
        if (entry is null)
            return false;
        lock (entry.Gate)
        {
            if (entry.Events.Any(e => e.EventId == value.EventId))
                return true;
            if (entry.Events.Count >= 1000)
                entry.Events.RemoveAt(0);
            entry.Events.Add(value);
            return true;
        }
    }

    internal bool AddApproval(string id, string approvalId, string digest, DateTimeOffset expiresAt)
    {
        if (GetAny(id) is null || string.IsNullOrWhiteSpace(approvalId) || string.IsNullOrWhiteSpace(digest))
            return false;
        return _approvals.TryAdd($"{id}:{approvalId}", new NavigatorApproval(digest, expiresAt));
    }

    internal bool ConsumeApproval(string id, string approvalId, string digest, DateTimeOffset now) =>
        _approvals.TryGetValue($"{id}:{approvalId}", out var approval) && approval.TryConsume(digest, now);

    internal bool Execute(string id, NavigatorCommand command, CommandGrant grant, DateTimeOffset now)
    {
        EvictExpired(now);
        var session = GetAny(id);
        if (session is null || !session.Grants.TryGetValue(command.CommandId, out var current) || !ReferenceEquals(current, grant) ||
            !grant.IsValidFor(id, session.Tenant, session.Principal, session.ClientInstance, command.CommandId,
                command.Sequence, command.Action, command.TargetId, command.TargetRevision, command.ExpectedVersion, command.Args, now))
            return false;
        return session.Consumed.TryAdd(grant.Nonce, grant.ExpiresAt);
    }

    internal bool IssueGrant(string id, CommandGrant grant)
    {
        var session = GetAny(id);
        return session is not null && grant.NavigatorSessionId == id && grant.Tenant == session.Tenant &&
            grant.Principal == session.Principal && grant.ClientInstance == session.ClientInstance &&
            grant.ExpiresAt > _timeProvider.GetUtcNow() && session.Grants.TryAdd(grant.CommandId, grant);
    }

    internal CommandGrant? IssueGrant(string id, NavigatorCommand command, string tenant, string principal,
        NavigatorRegisteredTarget target, DateTimeOffset now)
    {
        EvictExpired(now);
        var session = Get(id, tenant, principal);
        if (session is null || command.NavigatorSessionId != id || command.Sequence < 0 ||
            string.IsNullOrWhiteSpace(command.CommandId) || command.CommandId.Length > 128 ||
            string.IsNullOrWhiteSpace(command.IdempotencyKey) || command.IdempotencyKey.Length > 128 ||
            target.Descriptor.TargetId != command.TargetId || target.Revision != command.TargetRevision ||
            !target.Descriptor.AllowedActions.Contains(command.Action) ||
            !session.Grants.TryAdd(command.CommandId, CreateGrant(session, command, tenant, principal, now)))
            return null;

        return session.Grants[command.CommandId];
    }

    public void EvictExpired(DateTimeOffset now)
    {
        foreach (var (key, pending) in _pendingCommands)
        {
            bool remove;
            lock (pending.Gate)
                remove = pending.Consumed || pending.ExpiresAt <= now;
            if (remove)
                _pendingCommands.TryRemove(key, out _);
        }

        foreach (var (key, stored) in _receipts)
        {
            if (stored.ExpiresAt <= now)
                _receipts.TryRemove(key, out _);
        }

        foreach (var (_, session) in _sessions)
        {
            foreach (var (commandId, grant) in session.Grants)
            {
                if (grant.ExpiresAt <= now)
                    session.Grants.TryRemove(commandId, out _);
            }
            foreach (var (nonce, expiresAt) in session.Consumed)
            {
                if (expiresAt <= now)
                    session.Consumed.TryRemove(nonce, out _);
            }
        }
    }

    private static void CheckExpiry(SessionEntry session, DateTimeOffset now)
    {
        lock (session.Gate)
            CheckExpiryLocked(session, now);
    }

    private static void CheckExpiryLocked(SessionEntry session, DateTimeOffset now)
    {
        if (now >= session.ExpiresAt && !IsTerminal(session.StateMachine.State))
        {
            try
            { session.StateMachine.TransitionTo(NavigatorSessionState.Expired); }
            catch (InvalidOperationException) { }
        }
    }

    private static bool IsTerminal(NavigatorSessionState state) =>
        state is NavigatorSessionState.Completed or NavigatorSessionState.Failed or NavigatorSessionState.Cancelled or NavigatorSessionState.Expired;

    private static CommandGrant CreateGrant(SessionEntry session, NavigatorCommand command, string tenant,
        string principal, DateTimeOffset now) => new(command.CommandId, session.Id, command.Sequence,
        command.Action, command.TargetId, command.TargetRevision, CommandGrant.ComputeArgsHash(command.Args),
        tenant, principal, session.ClientInstance, command.ExpectedVersion, now.AddMinutes(1), Ulid.NewUlid().ToString());

    internal SessionEntry? GetAny(string id) => _sessions.GetValueOrDefault(id);

    internal sealed class SessionEntry(string id, string tenant, string principal, string clientInstance, string routeId, DateTimeOffset expiresAt)
    {
        internal string Id { get; } = id;
        internal string Tenant { get; } = tenant;
        internal string Principal { get; } = principal;
        internal string ClientInstance { get; } = clientInstance;
        internal string RouteId { get; } = routeId;
        internal DateTimeOffset ExpiresAt { get; } = expiresAt;
        internal OpenConnect.Navigator.NavigatorSession StateMachine { get; } = new(tenant, principal);
        internal object Gate { get; } = new();
        internal List<NavigatorEvent> Events { get; } = [];
        internal List<NavigatorTourPlan> Tours { get; } = [];
        internal ConcurrentDictionary<string, CommandGrant> Grants { get; } = new(StringComparer.Ordinal);
        internal ConcurrentDictionary<string, DateTimeOffset> Consumed { get; } = new(StringComparer.Ordinal);
    }
}
