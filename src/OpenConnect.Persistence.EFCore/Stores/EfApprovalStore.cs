using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Persistence.EFCore.Entities;

namespace OpenConnect.Persistence.EFCore.Stores;

internal sealed class EfApprovalStore<TContext>(TContext context, TimeProvider? timeProvider = null) : IApprovalStore where TContext : DbContext
{
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    public async Task<ApprovalRecord> CreateAsync(ApprovalRecord record, CancellationToken ct = default)
    {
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
            BoundArgumentsHash = null,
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
            ExpiresAt = new DateTimeOffset(DateTime.SpecifyKind(row.ExpiresUtc, DateTimeKind.Utc))
        };
    }

    public async Task DecideAsync(Guid id, TenantId tenantId, PrincipalId principalId, string decision, CancellationToken ct = default)
    {
        var tenantScope = UlidGuidMapper.Scope(tenantId.Value);
        var principalScope = UlidGuidMapper.Scope(principalId.Value);
        var nowUtc = _time.GetUtcNow().UtcDateTime;
        var updated = await context.Set<ApprovalEntity>()
            .Where(x => x.ApprovalId == id && x.TenantScope == tenantScope
                && x.PrincipalScope == principalScope && x.ExpiresUtc > nowUtc)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Decision, decision)
                .SetProperty(x => x.State, "decided")
                .SetProperty(x => x.DecidedUtc, nowUtc), ct).ConfigureAwait(false);
        if (updated == 0)
            throw new KeyNotFoundException("approval_not_found");
    }
}
