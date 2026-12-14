using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Persistence.EFCore.Entities;

namespace OpenConnect.Persistence.EFCore.Stores;

internal sealed class EfOutboxStore<TContext>(TContext context) : OpenConnect.Abstractions.IOutboxStore where TContext : DbContext
{
    public async Task<OutboxEntry> EnqueueAsync(OutboxEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var tenantScope = entry.TenantId is { } tenantId ? UlidGuidMapper.Scope(tenantId.Value) : "";
        var eventId = string.IsNullOrWhiteSpace(entry.EventId) ? entry.Id.ToString("D") : entry.EventId.Trim();
        var now = DateTime.UtcNow;
        context.Add(new OutboxEntity
        {
            Id = entry.Id,
            TenantScope = tenantScope,
            EventId = eventId,
            Subject = entry.Type,
            SanitizedPayload = entry.Payload,
            Status = "pending",
            CreatedUtc = now,
            NextAttemptUtc = now
        });
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return entry with { EventId = eventId };
    }

    public async Task<IReadOnlyList<OutboxEntry>> GetPendingAsync(int limit, CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(limit));
        var now = DateTime.UtcNow;
        var rows = await context.Set<OutboxEntity>().AsNoTracking().Where(x => x.Status == "pending" && x.NextAttemptUtc <= now).OrderBy(x => x.NextAttemptUtc).ThenBy(x => x.Id).Take(limit).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(x => new OutboxEntry(x.Id, x.Subject, x.SanitizedPayload)
        {
            TenantId = TryParseTenantId(x.TenantScope),
            EventId = x.EventId
        }).ToArray();
    }

    private static TenantId? TryParseTenantId(string? scope)
    {
        if (string.IsNullOrWhiteSpace(scope))
            return null;
        try
        {
            return new TenantId(Ulid.Parse(scope));
        }
        catch (FormatException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public async Task MarkDeliveredAsync(Guid entryId, CancellationToken cancellationToken = default)
    {
        var row = await context.Set<OutboxEntity>().SingleOrDefaultAsync(x => x.Id == entryId, cancellationToken).ConfigureAwait(false);
        if (row is null)
            return;
        row.Status = "delivered";
        row.PublishedUtc = DateTime.UtcNow;
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
