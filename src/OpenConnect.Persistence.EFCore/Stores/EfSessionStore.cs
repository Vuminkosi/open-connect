using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Persistence.EFCore.Entities;

namespace OpenConnect.Persistence.EFCore.Stores;

internal sealed class EfSessionStore<TContext>(TContext context) : ISessionStore where TContext : DbContext
{
    public async Task<SessionRecord?> GetAsync(SessionId sessionId, TenantId tenantId, PrincipalId principalId, CancellationToken ct = default)
    {
        var entity = await context.Set<SessionEntity>().AsNoTracking().SingleOrDefaultAsync(x => x.SessionId == UlidGuidMapper.ToGuid(sessionId.Value) && x.TenantScope == UlidGuidMapper.Scope(tenantId.Value) && x.PrincipalScope == UlidGuidMapper.Scope(principalId.Value), ct).ConfigureAwait(false);
        return entity is null ? null : new(new(UlidGuidMapper.FromGuid(entity.SessionId)), tenantId, principalId, entity.Version)
        {
            CreatedAt = new DateTimeOffset(DateTime.SpecifyKind(entity.CreatedUtc, DateTimeKind.Utc)),
        };
    }

    public async Task<SessionRecord> UpsertAsync(SessionRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        var id = UlidGuidMapper.ToGuid(record.Id.Value);
        var tenant = UlidGuidMapper.Scope(record.TenantId.Value);
        var principal = UlidGuidMapper.Scope(record.PrincipalId.Value);
        var entity = await context.Set<SessionEntity>().SingleOrDefaultAsync(x => x.SessionId == id && x.TenantScope == tenant && x.PrincipalScope == principal, ct).ConfigureAwait(false);
        // DateTime.UtcNow is the approved interim clock; no IClock dependency is introduced.
        var now = DateTime.UtcNow;
        SessionEntity target;
        if (entity is null)
        {
            target = new SessionEntity
            {
                SessionId = id,
                TenantScope = tenant,
                PrincipalScope = principal,
                Version = record.Version,
                CreatedUtc = record.CreatedAt?.UtcDateTime ?? now,
                UpdatedUtc = now
            };
            context.Add(target);
        }
        else
        {
            if (record.Version < entity.Version)
                throw new InvalidOperationException($"{ErrorCodes.Conflict}: session version cannot regress from {entity.Version} to {record.Version}.");
            entity.Version = record.Version;
            entity.UpdatedUtc = now;
            target = entity;
        }

        try
        {
            await context.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            context.Entry(target).State = EntityState.Detached;
            throw new InvalidOperationException($"{ErrorCodes.EfConcurrencyConflict}: concurrent session update detected.");
        }
        catch (DbUpdateException ex) when (EfProviderErrors.IsUniqueConstraintViolation(ex))
        {
            context.Entry(target).State = EntityState.Detached;
            throw new InvalidOperationException($"{ErrorCodes.Conflict}: session already exists or collided with a concurrent create.");
        }

        return new(record.Id, record.TenantId, record.PrincipalId, target.Version)
        {
            CreatedAt = new DateTimeOffset(DateTime.SpecifyKind(target.CreatedUtc, DateTimeKind.Utc))
        };
    }
}
