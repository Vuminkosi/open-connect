using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Persistence.EFCore.Entities;

namespace OpenConnect.Persistence.EFCore.Stores;

internal sealed class EfApprovalStore<TContext>(TContext context, TimeProvider? timeProvider = null) : IApprovalStore where TContext : DbContext
{
    private static readonly HashSet<string> AllowedDecisions = new(StringComparer.Ordinal) { "approved", "denied" };
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public async Task<ApprovalRecord> CreateAsync(ApprovalRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Decision is not null && !AllowedDecisions.Contains(record.Decision))
            throw new ArgumentException("Approval decision must be 'approved' or 'denied'.", nameof(record));

        // EF-02F master-approved interim mapping.
        var now = _time.GetUtcNow();
        var expiresAt = record.ExpiresAt ?? now.AddDays(30);
        context.Set<ApprovalEntity>().Add(new ApprovalEntity
        {
            ApprovalId = record.Id,
            TenantScope = UlidGuidMapper.Scope(record.TenantId.Value),
            PrincipalScope = UlidGuidMapper.Scope(record.PrincipalId.Value),
            TaskId = UlidGuidMapper.ToGuid(record.TaskId.Value),
            State = record.State,
            Decision = record.Decision,
            BoundArgumentsHash = record.BoundArgumentsHash,
            CreatedUtc = now.UtcDateTime,
            ExpiresUtc = expiresAt.UtcDateTime,
            DecidedUtc = null
        });
        await context.SaveChangesAsync(ct).ConfigureAwait(false);
        return record;
    }

    public async Task<ApprovalRecord?> GetAsync(Guid id, TenantId tenantId, PrincipalId principalId, CancellationToken ct = default)
    {
        var tenantScope = UlidGuidMapper.Scope(tenantId.Value);
        var principalScope = UlidGuidMapper.Scope(principalId.Value);
        var nowUtc = _time.GetUtcNow().UtcDateTime;
        var row = await context.Set<ApprovalEntity>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.ApprovalId == id && x.TenantScope == tenantScope
                && x.PrincipalScope == principalScope && x.ExpiresUtc > nowUtc, ct).ConfigureAwait(false);
        return row is null ? null : new ApprovalRecord(row.ApprovalId, tenantId, principalId,
            new TaskId(UlidGuidMapper.FromGuid(row.TaskId)), row.State, row.Decision)
        {
            ExpiresAt = new DateTimeOffset(DateTime.SpecifyKind(row.ExpiresUtc, DateTimeKind.Utc)),
            BoundArgumentsHash = row.BoundArgumentsHash
        };
    }

    public async Task DecideAsync(Guid id, TenantId tenantId, PrincipalId principalId, string decision, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(decision) || !AllowedDecisions.Contains(decision))
            throw new ArgumentException("Approval decision must be 'approved' or 'denied'.", nameof(decision));

        var tenantScope = UlidGuidMapper.Scope(tenantId.Value);
        var principalScope = UlidGuidMapper.Scope(principalId.Value);
        var nowUtc = _time.GetUtcNow().UtcDateTime;
        var updated = await context.Set<ApprovalEntity>()
            .Where(x => x.ApprovalId == id && x.TenantScope == tenantScope
                && x.PrincipalScope == principalScope && x.ExpiresUtc > nowUtc
                && x.State != "decided" && x.DecidedUtc == null)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Decision, decision)
                .SetProperty(x => x.State, "decided")
                .SetProperty(x => x.DecidedUtc, nowUtc), ct).ConfigureAwait(false);
        if (updated > 0)
            return;

        var existing = await context.Set<ApprovalEntity>().AsNoTracking()
            .SingleOrDefaultAsync(x => x.ApprovalId == id && x.TenantScope == tenantScope
                && x.PrincipalScope == principalScope && x.ExpiresUtc > nowUtc, ct).ConfigureAwait(false);
        if (existing is not null && (string.Equals(existing.State, "decided", StringComparison.Ordinal) || existing.DecidedUtc is not null))
            throw new InvalidOperationException($"{ErrorCodes.Conflict}: approval has already been decided.");

        throw new KeyNotFoundException("approval_not_found");
    }
}
