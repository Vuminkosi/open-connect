namespace OpenConnect.Abstractions.Persistence;

/// <summary>Provider-independent storage contract for write-once approval state.</summary>
public interface IApprovalStore
{
    /// <summary>Gets a non-expired approval only when its tenant and principal match.</summary>
    Task<ApprovalRecord?> GetAsync(Guid id, TenantId tenantId, PrincipalId principalId, CancellationToken ct = default);

    /// <summary>Creates a pending approval record with optional expiry and argument binding digest.</summary>
    Task<ApprovalRecord> CreateAsync(ApprovalRecord record, CancellationToken ct = default);

    /// <summary>
    /// Records a write-once decision (<c>approved</c> or <c>denied</c>) for an undecided, non-expired approval
    /// belonging to the specified principal and tenant.
    /// Throws <see cref="ArgumentException"/> for unsupported decision values,
    /// <see cref="InvalidOperationException"/> with <see cref="ErrorCodes.Conflict"/> if the approval was already decided,
    /// and <see cref="KeyNotFoundException"/> if the approval does not exist in scope or has expired.
    /// </summary>
    Task DecideAsync(Guid id, TenantId tenantId, PrincipalId principalId, string decision, CancellationToken ct = default);
}
