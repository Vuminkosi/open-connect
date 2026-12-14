using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenConnect.Abstractions;

namespace OpenConnect.Tools;

/// <summary>Server-side policy decision for a single tool invocation.</summary>
public interface IToolAccessPolicy
{
    ValueTask<bool> IsAllowedAsync(ToolAccessRequest request, CancellationToken cancellationToken);
}

/// <summary>The principal and resource scope evaluated for every discovery or invocation.</summary>
public sealed record ToolAccessRequest(
    AgentId AgentId,
    ToolId ToolId,
    PrincipalId PrincipalId,
    TenantId TenantId,
    TaskId TaskId);

/// <summary>A server-issued, single-use authorization bound to exact canonical arguments and identity scope.</summary>
public sealed class ToolApproval
{
    internal ToolApproval(string id, AgentId agentId, ToolId toolId, PrincipalId principalId,
        TenantId tenantId, TaskId taskId, string argumentsHash, DateTimeOffset expiresAt)
    {
        Id = id;
        AgentId = agentId;
        ToolId = toolId;
        PrincipalId = principalId;
        TenantId = tenantId;
        TaskId = taskId;
        ArgumentsHash = argumentsHash;
        ExpiresAt = expiresAt;
    }

    public string Id { get; }
    public AgentId AgentId { get; }
    public ToolId ToolId { get; }
    public PrincipalId PrincipalId { get; }
    public TenantId TenantId { get; }
    public TaskId TaskId { get; }
    public string ArgumentsHash { get; }
    public DateTimeOffset ExpiresAt { get; }
}

/// <summary>
/// Single-use approval consumption ledger that prevents <see cref="ToolApproval"/> replay.
/// Hosts running multiple instances or requiring replay protection across restarts should supply
/// a durable, atomic implementation (for example backed by PostgreSQL or Redis).
/// </summary>
public interface IToolApprovalLedger
{
    /// <summary>
    /// Atomically marks <paramref name="approvalId"/> as consumed until <paramref name="expiresAt"/>.
    /// Returns <c>true</c> only on the first consumption; returns <c>false</c> if already consumed.
    /// </summary>
    bool TryConsume(string approvalId, DateTimeOffset expiresAt, DateTimeOffset utcNow);

    /// <summary>
    /// Asynchronously and atomically marks <paramref name="approvalId"/> as consumed until <paramref name="expiresAt"/>.
    /// Returns <c>true</c> only on the first consumption; returns <c>false</c> if already consumed.
    /// </summary>
    ValueTask<bool> TryConsumeAsync(
        string approvalId,
        DateTimeOffset expiresAt,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default in-memory <see cref="IToolApprovalLedger"/> that evicts consumed approval IDs once expired.
/// Suitable for single-instance hosts; use a durable <see cref="IToolApprovalLedger"/> for multi-instance
/// or restart-surviving replay protection.
/// </summary>
public sealed class InMemoryToolApprovalLedger(TimeProvider? timeProvider = null) : IToolApprovalLedger
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _consumed = new(StringComparer.Ordinal);

    /// <summary>Current number of tracked consumed approval entries retained in memory.</summary>
    public int Count => _consumed.Count;

    /// <inheritdoc />
    public bool TryConsume(string approvalId, DateTimeOffset expiresAt, DateTimeOffset utcNow)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(approvalId);
        PurgeExpired(utcNow);
        if (expiresAt <= utcNow)
            return false;
        return _consumed.TryAdd(approvalId, expiresAt);
    }

    /// <inheritdoc />
    public ValueTask<bool> TryConsumeAsync(
        string approvalId,
        DateTimeOffset expiresAt,
        DateTimeOffset utcNow,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(TryConsume(approvalId, expiresAt, utcNow));
    }

    /// <summary>Removes all consumed approval entries whose expiry is at or before the current clock time.</summary>
    /// <returns>The number of expired entries removed.</returns>
    public int PurgeExpired() => PurgeExpired(_timeProvider.GetUtcNow());

    private int PurgeExpired(DateTimeOffset utcNow)
    {
        var removed = 0;
        foreach (var entry in _consumed)
        {
            if (entry.Value <= utcNow && _consumed.TryRemove(entry))
                removed++;
        }
        return removed;
    }
}

/// <summary>Provides policy filtering and one-time approval validation for tool use.</summary>
public sealed class ToolAuthorizationService
{
    private readonly IToolAccessPolicy _policy;
    private readonly TimeProvider _timeProvider;
    private readonly IToolApprovalLedger _approvalLedger;

    /// <summary>
    /// Creates a service backed by <paramref name="approvalLedger"/>, or an in-memory expiring
    /// <see cref="InMemoryToolApprovalLedger"/> when omitted.
    /// </summary>
    public ToolAuthorizationService(IToolAccessPolicy policy, TimeProvider? timeProvider = null, IToolApprovalLedger? approvalLedger = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        _policy = policy;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _approvalLedger = approvalLedger ?? new InMemoryToolApprovalLedger(_timeProvider);
    }

    public ValueTask<bool> IsAllowedAsync(ToolAccessRequest request, CancellationToken cancellationToken = default) =>
        _policy.IsAllowedAsync(request, cancellationToken);

    public ToolApproval CreateApproval(ToolAccessRequest request, JsonElement arguments, TimeSpan lifetime)
    {
        if (lifetime <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(lifetime));
        return new ToolApproval(Guid.NewGuid().ToString("N"), request.AgentId, request.ToolId,
            request.PrincipalId, request.TenantId, request.TaskId, HashArguments(arguments), _timeProvider.GetUtcNow() + lifetime);
    }

    /// <summary>Validates and atomically consumes a single-use approval synchronously.</summary>
    public bool ConsumeApproval(ToolApproval? approval, ToolAccessRequest request, JsonElement arguments)
    {
        var now = _timeProvider.GetUtcNow();
        if (!ValidateApprovalCore(approval, request, arguments, now))
            return false;

        return _approvalLedger.TryConsume(approval!.Id, approval.ExpiresAt, now);
    }

    /// <summary>Validates and atomically consumes a single-use approval asynchronously via the configured ledger.</summary>
    public ValueTask<bool> ConsumeApprovalAsync(
        ToolApproval? approval,
        ToolAccessRequest request,
        JsonElement arguments,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _timeProvider.GetUtcNow();
        if (!ValidateApprovalCore(approval, request, arguments, now))
            return ValueTask.FromResult(false);

        return _approvalLedger.TryConsumeAsync(approval!.Id, approval.ExpiresAt, now, cancellationToken);
    }

    private static bool ValidateApprovalCore(
        ToolApproval? approval,
        ToolAccessRequest request,
        JsonElement arguments,
        DateTimeOffset now)
    {
        if (approval is null || approval.ExpiresAt <= now ||
            approval.AgentId != request.AgentId || approval.ToolId != request.ToolId ||
            approval.PrincipalId != request.PrincipalId || approval.TenantId != request.TenantId ||
            approval.TaskId != request.TaskId)
            return false;

        var expected = Convert.FromHexString(HashArguments(arguments));
        byte[] actual;
        try
        { actual = Convert.FromHexString(approval.ArgumentsHash); }
        catch (FormatException) { return false; }

        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    /// <summary>Hashes JSON independent of object property order; arrays retain their order.</summary>
    public static string HashArguments(JsonElement arguments)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            WriteCanonical(writer, arguments);
        return Convert.ToHexString(SHA256.HashData(stream.ToArray()));
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                { writer.WritePropertyName(property.Name); WriteCanonical(writer, property.Value); }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }
}
