namespace OpenConnect.Docs.Cloud;

/// <summary>Immutable account view used during credential verification.</summary>
public sealed record CloudLocalAccountAuthSnapshot(
    Guid Id,
    string EmailNormalized,
    string EmailDisplay,
    string PasswordHash,
    string SecurityStamp,
    int FailedCount,
    DateTimeOffset? LockoutUntil);

/// <summary>Minimal account view used to revalidate an already-issued cookie.</summary>
public sealed record CloudLocalAccountSessionSnapshot(Guid Id, string SecurityStamp);

public sealed record CloudLocalBootstrapState(CloudLocalAccountAuthSnapshot? Account, bool TenantExists);

public sealed record CloudLocalMembershipSnapshot(string Role, int Revision, int LastRevision);

/// <summary>
/// Fully resolved bootstrap intent. Applied transactionally by the store so membership
/// revision and revision row move together and stale application grants cannot revalidate.
/// </summary>
public sealed record CloudLocalBootstrapPlan(
    Guid TenantId,
    Guid AccountId,
    bool CreateAccount,
    string EmailNormalized,
    string EmailDisplay,
    string? PasswordHash,
    string SecurityStamp,
    bool RotateSecurityStamp,
    bool ClearLockout,
    string OrganizationName,
    bool CreateTenant,
    string SubjectIssuer,
    string SubjectId,
    string SubjectHash,
    int MembershipRevision,
    bool CreateMembership,
    bool UpdateMembership,
    IReadOnlyList<string> Audits);

/// <summary>
/// Persistence contract for local accounts. Kept abstract so lockout, bootstrap and session
/// logic can be unit-tested without PostgreSQL.
/// </summary>
public interface ICloudLocalAccountStore
{
    Task<CloudLocalAccountAuthSnapshot?> FindByNormalizedEmailAsync(string normalizedEmail, CancellationToken cancellationToken);

    Task<CloudLocalAccountSessionSnapshot?> FindSessionAsync(Guid accountId, CancellationToken cancellationToken);

    /// <summary>
    /// Atomically increments <c>FailedCount</c> only when the observed count still matches,
    /// returning <c>false</c> when another writer won the race.
    /// </summary>
    Task<bool> RecordFailureAsync(Guid accountId, int expectedFailedCount, int failedCount,
        DateTimeOffset? lockoutUntil, DateTimeOffset now, CancellationToken cancellationToken);

    Task ResetFailuresAsync(Guid accountId, DateTimeOffset now, CancellationToken cancellationToken);

    Task<CloudLocalBootstrapState> LoadBootstrapStateAsync(Guid tenantId, CancellationToken cancellationToken);

    Task<CloudLocalMembershipSnapshot?> FindMembershipAsync(Guid tenantId, string subjectIssuer, string subjectId,
        string subjectHash, CancellationToken cancellationToken);

    Task ApplyBootstrapAsync(CloudLocalBootstrapPlan plan, CancellationToken cancellationToken);
}
