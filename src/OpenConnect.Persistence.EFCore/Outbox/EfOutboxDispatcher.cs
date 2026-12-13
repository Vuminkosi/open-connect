using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Persistence.EFCore.Configuration;
using OpenConnect.Persistence.EFCore.Entities;
using OpenConnect.Persistence.EFCore.Providers;

namespace OpenConnect.Persistence.EFCore.Outbox;

internal sealed class EfOutboxDispatcher
{
    public async Task<int> ExecuteBatchAsync<TContext>(TContext db, OpenConnectOutboxClaimStrategy strategy, OutboxClaimRequest request, ICommittedOutboxPublisher publisher, int maxAttempts, CancellationToken ct)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(publisher);
        if (maxAttempts is < 1 or > 100)
            throw new ArgumentOutOfRangeException(nameof(maxAttempts));

        var dialect = EfOutboxClaimDialectSelector.Select(db, strategy);
        var claims = await dialect.ClaimBatchAsync(db, request, ct).ConfigureAwait(false);
        var delivered = 0;
        foreach (var claim in claims)
        {
            try
            {
                var row = await db.Set<OutboxEntity>().FindAsync([Guid.Parse(claim.EntryId)], ct).ConfigureAwait(false);
                if (row is null)
                    continue;
                await publisher.PublishAsync(row.Subject, row.EventId, row.SanitizedPayload, ct).ConfigureAwait(false);
                if (await dialect.CompleteClaimAsync(db, claim, ct).ConfigureAwait(false))
                    delivered++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                var id = Guid.Parse(claim.EntryId);
                var row = await db.Set<OutboxEntity>().FindAsync([id], ct).ConfigureAwait(false);
                if (row is null)
                    continue;

                var nextAttempt = DateTime.UtcNow + TimeSpan.FromSeconds(Math.Min(300, Math.Pow(2, Math.Min(row.Attempts + (row.Attempts == int.MaxValue ? 0 : 1), 8))));
                var permanentFailure = exception is OutboxPermanentFailureException;
                await db.Set<OutboxEntity>()
                    .Where(x => x.Id == id && x.Status == "pending" && x.LeaseOwner == claim.LeaseOwner &&
                        x.FencingVersion == claim.FencingVersion && x.LeaseExpiresUtc > DateTime.UtcNow)
                    .ExecuteUpdateAsync(updates => updates
                        .SetProperty(x => x.Attempts, x => x.Attempts == int.MaxValue ? int.MaxValue : x.Attempts + 1)
                        .SetProperty(x => x.NextAttemptUtc, nextAttempt)
                        .SetProperty(x => x.LeaseOwner, (string?)null)
                        .SetProperty(x => x.LeaseExpiresUtc, (DateTime?)null)
                        .SetProperty(x => x.Status, x => permanentFailure && x.Attempts >= maxAttempts - 1 ? "quarantined" : x.Status), ct)
                    .ConfigureAwait(false);
                db.Entry(row).State = EntityState.Detached;
            }
        }
        // Claims, publication completion, and retry updates use short SaveChanges transactions;
        // no database transaction is held across the external publish operation.
        return delivered;
    }
}
