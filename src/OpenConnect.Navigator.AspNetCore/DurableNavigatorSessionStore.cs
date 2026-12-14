using System.Collections.Concurrent;
using OpenConnect.Abstractions;
using OpenConnect.Navigator;
using OpenConnect.Navigator.Operational.Durable;

namespace OpenConnect.Navigator.AspNetCore;

/// <summary>
/// Durable <see cref="INavigatorSessionStore"/> adapter backed by <see cref="IDurableNavigatorStore"/>.
/// Persists session snapshots, approvals, receipts, and session events through the operational store boundary.
/// </summary>
public sealed class DurableNavigatorSessionStore : INavigatorSessionStore
{
    private readonly IDurableNavigatorStore _durable;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _sessionTtl;
    private readonly TimeSpan _receiptTtl = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, SessionMetadata> _sessionMeta = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PendingEntry> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, CommandGrant>> _grants = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, DateTimeOffset>> _consumedNonces = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, List<NavigatorTourPlan>> _tours = new(StringComparer.Ordinal);

    public DurableNavigatorSessionStore(IDurableNavigatorStore durable, TimeProvider? timeProvider = null, TimeSpan? sessionTtl = null)
    {
        _durable = durable ?? throw new ArgumentNullException(nameof(durable));
        _timeProvider = timeProvider ?? TimeProvider.System;
        var ttl = sessionTtl ?? TimeSpan.FromHours(1);
        if (ttl <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(sessionTtl), "Session TTL must be positive.");
        _sessionTtl = ttl;
    }

    /// <inheritdoc />
    public bool IsDurable => true;

    public NavigatorSession? Get(string id, string tenant, string principal)
    {
        var core = _durable.GetSessionAsync(id, tenant, principal).AsTask().GetAwaiter().GetResult();
        if (core is null)
            return null;

        _sessionMeta.TryGetValue(id, out var meta);
        var clientInstance = core.ClientInstance ?? meta?.ClientInstance ?? string.Empty;
        var routeId = core.RouteId ?? meta?.RouteId ?? string.Empty;
        var expiresAt = meta?.ExpiresAt;

        var now = _timeProvider.GetUtcNow();
        if (expiresAt.HasValue && now >= expiresAt.Value && !IsTerminal(core.State))
        {
            if (TransitionState(id, tenant, principal, NavigatorSessionState.Expired, now))
                core = _durable.GetSessionAsync(id, tenant, principal).AsTask().GetAwaiter().GetResult() ?? core;
        }

        return new NavigatorSession(id, core.TenantId, core.PrincipalId, clientInstance, routeId)
        {
            State = core.State,
            Revision = core.Revision,
            ExpiresAt = expiresAt
        };
    }

    public NavigatorSession Create(string tenant, string principal, string clientInstance, string routeId)
    {
        var id = _durable.CreateSessionAsync(tenant, principal, clientInstance, routeId).AsTask().GetAwaiter().GetResult();
        var now = _timeProvider.GetUtcNow();
        var expiresAt = now.Add(_sessionTtl);
        _sessionMeta[id] = new SessionMetadata(tenant, principal, clientInstance, routeId, expiresAt);
        return new NavigatorSession(id, tenant, principal, clientInstance, routeId)
        {
            State = NavigatorSessionState.Created,
            Revision = 0,
            ExpiresAt = expiresAt
        };
    }

    public bool TransitionState(string id, string tenant, string principal, NavigatorSessionState nextState, DateTimeOffset now)
    {
        var core = _durable.GetSessionAsync(id, tenant, principal).AsTask().GetAwaiter().GetResult();
        if (core is null)
            return false;

        _sessionMeta.TryGetValue(id, out var meta);
        var clientInstance = !string.IsNullOrWhiteSpace(core.ClientInstance) ? core.ClientInstance : (meta?.ClientInstance ?? "client");
        var routeId = !string.IsNullOrWhiteSpace(core.RouteId) ? core.RouteId : (meta?.RouteId ?? "default");

        if (meta is not null && now >= meta.ExpiresAt && !IsTerminal(core.State) && nextState != NavigatorSessionState.Expired)
        {
            TryPersistHop(id, tenant, principal, core, clientInstance, routeId, NavigatorSessionState.Expired, now);
            return false;
        }

        if (core.State == nextState)
            return true;

        var hops = ResolveHops(core.State, nextState);
        if (hops.Length == 0)
            return false;

        foreach (var hop in hops)
        {
            if (!TryPersistHop(id, tenant, principal, core, clientInstance, routeId, hop, now))
                return false;
            core = _durable.GetSessionAsync(id, tenant, principal).AsTask().GetAwaiter().GetResult();
            if (core is null)
                return false;
        }

        return true;
    }

    public bool AddPending(string id, NavigatorCommand command, string tenant, string principal, DateTimeOffset expiresAt)
    {
        EvictExpired(_timeProvider.GetUtcNow());
        if (Get(id, tenant, principal) is null || command.NavigatorSessionId != id || string.IsNullOrWhiteSpace(command.CommandId))
            return false;

        var digest = CommandGrant.ComputeArgsHash(command.Args);
        var outcome = _durable.CreatePendingApprovalAsync(id, tenant, principal,
            new NavigatorApprovalRecord(id, command.CommandId, digest, expiresAt)).AsTask().GetAwaiter().GetResult();
        if (outcome != NavigatorStoreOutcome.Succeeded)
            return false;

        var key = $"{id}:{command.CommandId}";
        _pending[key] = new PendingEntry(command, tenant, principal, digest, expiresAt, HasDurableApproval: true);
        return true;
    }

    public bool ApprovePending(string id, string commandId, string digest, string tenant, string principal, DateTimeOffset now)
    {
        EvictExpired(now);
        var key = $"{id}:{commandId}";
        if (!_pending.TryGetValue(key, out var entry))
            return false;

        lock (entry.Gate)
        {
            if (entry.Consumed || entry.ExpiresAt <= now)
            {
                _pending.TryRemove(key, out _);
                return false;
            }
            if (entry.Tenant != tenant || entry.Principal != principal || !DigestMatches(entry.ArgsHash, digest))
                return false;
            entry.Approved = true;
            entry.ExpiresAt = now.AddMinutes(5);
            return true;
        }
    }

    public NavigatorCommand? ConsumeApproved(string id, string commandId, string tenant, string principal, DateTimeOffset now)
    {
        EvictExpired(now);
        var key = $"{id}:{commandId}";
        if (!_pending.TryGetValue(key, out var entry))
            return null;

        lock (entry.Gate)
        {
            if (entry.Consumed || entry.ExpiresAt <= now)
            {
                _pending.TryRemove(key, out _);
                return null;
            }
            if (!entry.Approved || entry.Tenant != tenant || entry.Principal != principal)
                return null;
            entry.Consumed = true;
            return entry.Command;
        }
    }

    public CommandGrant? IssueGrant(string id, NavigatorCommand command, string tenant, string principal,
        NavigatorRegisteredTarget target, DateTimeOffset now)
    {
        EvictExpired(now);
        var session = Get(id, tenant, principal);
        if (session is null || command.NavigatorSessionId != id || command.Sequence < 0 ||
            string.IsNullOrWhiteSpace(command.CommandId) || command.CommandId.Length > 128 ||
            string.IsNullOrWhiteSpace(command.IdempotencyKey) || command.IdempotencyKey.Length > 128 ||
            target.Descriptor.TargetId != command.TargetId || target.Revision != command.TargetRevision ||
            !target.Descriptor.AllowedActions.Contains(command.Action))
            return null;

        var grants = _grants.GetOrAdd(id, _ => new ConcurrentDictionary<string, CommandGrant>(StringComparer.Ordinal));
        var grant = new CommandGrant(command.CommandId, session.Id, command.Sequence,
            command.Action, command.TargetId, command.TargetRevision, CommandGrant.ComputeArgsHash(command.Args),
            tenant, principal, session.ClientInstance, command.ExpectedVersion, now.AddMinutes(1), Ulid.NewUlid().ToString());
        return grants.TryAdd(command.CommandId, grant) ? grant : null;
    }

    public bool Execute(string id, NavigatorCommand command, CommandGrant grant, DateTimeOffset now)
    {
        EvictExpired(now);
        if (!_grants.TryGetValue(id, out var grants) || !grants.TryGetValue(command.CommandId, out var current) || !ReferenceEquals(current, grant))
            return false;

        var session = Get(id, grant.Tenant, grant.Principal);
        if (session is null || !grant.IsValidFor(id, session.Tenant, session.Principal, session.ClientInstance, command.CommandId,
                command.Sequence, command.Action, command.TargetId, command.TargetRevision, command.ExpectedVersion, command.Args, now))
            return false;

        var consumed = _consumedNonces.GetOrAdd(id, _ => new ConcurrentDictionary<string, DateTimeOffset>(StringComparer.Ordinal));
        return consumed.TryAdd(grant.Nonce, grant.ExpiresAt);
    }

    public NavigatorExecutionReceipt? GetReceipt(string tenant, string principal, string idempotencyKey, DateTimeOffset now)
    {
        var record = _durable.GetReceiptAsync(tenant, principal, idempotencyKey, now).AsTask().GetAwaiter().GetResult();
        return record?.Result as NavigatorExecutionReceipt;
    }

    public NavigatorExecutionReceipt? SaveReceipt(string id, string tenant, string principal, NavigatorCommand command, CommandGrant grant, DateTimeOffset now)
    {
        EvictExpired(now);
        var key = $"{id}:{command.CommandId}";
        var hasPendingApproval = _pending.TryRemove(key, out var entry) && entry.HasDurableApproval;

        if (!hasPendingApproval)
        {
            var existing = GetReceipt(tenant, principal, command.IdempotencyKey, now);
            if (existing is not null)
                return existing.CommandId == command.CommandId && existing.ArgumentsHash == grant.ArgsHash ? existing : null;

            var createOutcome = _durable.CreatePendingApprovalAsync(id, tenant, principal,
                new NavigatorApprovalRecord(id, command.CommandId, grant.ArgsHash, now.AddMinutes(1))).AsTask().GetAwaiter().GetResult();
            if (createOutcome is not (NavigatorStoreOutcome.Succeeded or NavigatorStoreOutcome.Conflict))
                return null;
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

        var durableRecord = new NavigatorReceiptRecord(
            command.CommandId,
            command.IdempotencyKey,
            grant.ArgsHash,
            receipt,
            now.Add(_receiptTtl),
            command.Sequence);

        var result = _durable.ConsumeApprovalAndSaveReceiptAsync(
            id, tenant, principal, command.CommandId, grant.ArgsHash, now, durableRecord).AsTask().GetAwaiter().GetResult();

        if (result.Outcome != NavigatorStoreOutcome.Succeeded)
            return null;

        if (result.IsReplay)
            return GetReceipt(tenant, principal, command.IdempotencyKey, now) ?? receipt;

        return receipt;
    }

    public bool AppendEvent(string id, string tenant, string principal, NavigatorEvent value)
    {
        var outcome = _durable.AppendEventAsync(id, tenant, principal, value.Sequence, value).AsTask().GetAwaiter().GetResult();
        return outcome == NavigatorStoreOutcome.Succeeded;
    }

    public long NextEventSequence(string id, string tenant, string principal)
    {
        var events = _durable.GetEventsAsync(id, tenant, principal, 0).AsTask().GetAwaiter().GetResult();
        return events.Count == 0 ? 1 : events[^1].Sequence + 1;
    }

    public IReadOnlyList<NavigatorEvent> Events(string id, long after)
    {
        if (!_sessionMeta.TryGetValue(id, out var meta))
            return [];
        return Events(id, meta.Tenant, meta.Principal, after);
    }

    public IReadOnlyList<NavigatorEvent> Events(string id, string tenant, string principal, long after) =>
        _durable.GetEventsAsync(id, tenant, principal, after).AsTask().GetAwaiter().GetResult();

    public bool AcceptTour(string id, string tenant, string principal, NavigatorTourPlan plan, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var session = Get(id, tenant, principal);
        if (session is null || IsTerminal(session.State))
            return false;
        var list = _tours.GetOrAdd(id, _ => []);
        lock (list)
            list.Add(plan);
        return true;
    }

    public IReadOnlyList<NavigatorTourPlan> GetTours(string id, string tenant, string principal)
    {
        if (Get(id, tenant, principal) is null || !_tours.TryGetValue(id, out var list))
            return [];
        lock (list)
            return list.ToArray();
    }

    public void EvictExpired(DateTimeOffset now)
    {
        foreach (var (key, entry) in _pending)
        {
            bool remove;
            lock (entry.Gate)
                remove = entry.ExpiresAt <= now;
            if (remove)
                _pending.TryRemove(key, out _);
        }

        foreach (var (_, grants) in _grants)
        {
            foreach (var (commandId, grant) in grants)
            {
                if (grant.ExpiresAt <= now)
                    grants.TryRemove(commandId, out _);
            }
        }

        foreach (var (_, nonces) in _consumedNonces)
        {
            foreach (var (nonce, expiresAt) in nonces)
            {
                if (expiresAt <= now)
                    nonces.TryRemove(nonce, out _);
            }
        }
    }

    private bool TryPersistHop(string id, string tenant, string principal, OpenConnect.Navigator.NavigatorSession core,
        string clientInstance, string routeId, NavigatorSessionState next, DateTimeOffset now)
    {
        var expectedRevision = core.Revision;
        var candidate = OpenConnect.Navigator.NavigatorSession.Restore(
            new NavigatorSessionSnapshot(id, tenant, principal, core.State, clientInstance, routeId, expectedRevision));
        try
        { candidate.TransitionTo(next); }
        catch (InvalidOperationException) { return false; }

        var snapshot = new NavigatorSessionSnapshot(
            id, tenant, principal, candidate.State, clientInstance, routeId, candidate.Revision);
        var outcome = _durable.UpdateSessionSnapshotAsync(id, tenant, principal, snapshot, expectedRevision)
            .AsTask().GetAwaiter().GetResult();
        return outcome == NavigatorStoreOutcome.Succeeded;
    }

    private static NavigatorSessionState[] ResolveHops(NavigatorSessionState current, NavigatorSessionState target)
    {
        if (target == NavigatorSessionState.Running)
        {
            return current switch
            {
                NavigatorSessionState.Created or NavigatorSessionState.Pairing => [NavigatorSessionState.Ready, NavigatorSessionState.Running],
                NavigatorSessionState.Ready or NavigatorSessionState.Paused or NavigatorSessionState.AwaitingApproval => [NavigatorSessionState.Running],
                _ => []
            };
        }

        if (target == NavigatorSessionState.AwaitingApproval)
        {
            return current switch
            {
                NavigatorSessionState.Created or NavigatorSessionState.Pairing => [NavigatorSessionState.Ready, NavigatorSessionState.Running, NavigatorSessionState.AwaitingApproval],
                NavigatorSessionState.Ready or NavigatorSessionState.Paused => [NavigatorSessionState.Running, NavigatorSessionState.AwaitingApproval],
                NavigatorSessionState.Running => [NavigatorSessionState.AwaitingApproval],
                _ => []
            };
        }

        return [target];
    }

    private static bool IsTerminal(NavigatorSessionState state) =>
        state is NavigatorSessionState.Completed or NavigatorSessionState.Failed or NavigatorSessionState.Cancelled or NavigatorSessionState.Expired;

    private static bool DigestMatches(string expected, string actual)
    {
        try
        { return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expected), Convert.FromHexString(actual)); }
        catch (FormatException) { return false; }
    }

    private sealed record SessionMetadata(string Tenant, string Principal, string ClientInstance, string RouteId, DateTimeOffset ExpiresAt);

    private sealed class PendingEntry(NavigatorCommand command, string tenant, string principal, string argsHash, DateTimeOffset expiresAt, bool HasDurableApproval)
    {
        internal object Gate { get; } = new();
        internal NavigatorCommand Command { get; } = command;
        internal string Tenant { get; } = tenant;
        internal string Principal { get; } = principal;
        internal string ArgsHash { get; } = argsHash;
        internal DateTimeOffset ExpiresAt { get; set; } = expiresAt;
        internal bool HasDurableApproval { get; } = HasDurableApproval;
        internal bool Approved { get; set; }
        internal bool Consumed { get; set; }
    }
}
