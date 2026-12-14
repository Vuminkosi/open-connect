namespace OpenConnect.Abstractions.Persistence;

/// <summary>Persisted session state and its concurrency version.</summary>
public sealed record SessionRecord(SessionId Id, TenantId TenantId, PrincipalId PrincipalId, long Version)
{
    /// <summary>Original session creation time, when retained by the persistence provider.</summary>
    public DateTimeOffset? CreatedAt { get; init; }
}

/// <summary>Persisted distributed lease and fencing information.</summary>
public sealed record LeaseRecord(string ResourceKey, TenantId TenantId, string Owner, DateTimeOffset ExpiresAt, long FencingVersion);

/// <summary>Persisted approval state with an optional decision, expiry, and argument binding digest.</summary>
public sealed record ApprovalRecord(Guid Id, TenantId TenantId, PrincipalId PrincipalId, TaskId TaskId, string State, string? Decision)
{
    /// <summary>Optional absolute expiry of the approval.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>Optional cryptographic digest binding this approval to canonical tool arguments.</summary>
    public string? BoundArgumentsHash { get; init; }
}

/// <summary>Encrypted value associated with a privacy token and its scope.</summary>
public sealed record PrivacyTokenBinding(string TokenId, TenantId TenantId, string PrincipalOrWorkloadScope, SessionId SessionId, string EntityType, byte[] EncryptedValue, DateTimeOffset ExpiresAt);

/// <summary>A claimed outbox entry together with the lease fencing data.</summary>
public sealed record OutboxClaim(string EntryId, string TenantScope, long FencingVersion, string LeaseOwner, DateTimeOffset LeaseExpiry);
