using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Persistence.EFCore.Configuration;
using OpenConnect.Persistence.EFCore.Entities;

namespace OpenConnect.Persistence.EFCore.Providers;

internal sealed record OutboxClaimRequest(int BatchSize, DateTime DueBeforeUtc, string LeaseOwner, TimeSpan LeaseDuration);

internal interface IEfOutboxClaimDialect
{
    string Name { get; }
    Task<IReadOnlyList<OutboxClaim>> ClaimBatchAsync(DbContext context, OutboxClaimRequest request, CancellationToken ct);
    Task<bool> CompleteClaimAsync(DbContext context, OutboxClaim claim, CancellationToken ct);
}

internal sealed class OptimisticConcurrencyClaimDialect : IEfOutboxClaimDialect
{
    public string Name => nameof(OpenConnectOutboxClaimStrategy.OptimisticConcurrency);
    public Task<IReadOnlyList<OutboxClaim>> ClaimBatchAsync(DbContext context, OutboxClaimRequest request, CancellationToken ct) => OutboxClaimOperations.ClaimBatchAsync(context, request, ct);
    public Task<bool> CompleteClaimAsync(DbContext context, OutboxClaim claim, CancellationToken ct) => OutboxClaimOperations.CompleteClaimAsync(context, claim, ct);
}

internal sealed class SqliteClaimDialect : IEfOutboxClaimDialect
{
    public string Name => "Sqlite";

    // SQLite uses the same compare-and-swap implementation. SQLite serializes writers;
    // keep writes short and use a single writer per row rather than provider-specific SQL.
    public Task<IReadOnlyList<OutboxClaim>> ClaimBatchAsync(DbContext context, OutboxClaimRequest request, CancellationToken ct) => OutboxClaimOperations.ClaimBatchAsync(context, request, ct);
    public Task<bool> CompleteClaimAsync(DbContext context, OutboxClaim claim, CancellationToken ct) => OutboxClaimOperations.CompleteClaimAsync(context, claim, ct);
}

internal static class OutboxClaimOperations
{
    internal static async Task<IReadOnlyList<OutboxClaim>> ClaimBatchAsync(DbContext context, OutboxClaimRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.BatchSize is < 1 or > 1000)
            throw new ArgumentOutOfRangeException(nameof(request.BatchSize));
        if (string.IsNullOrWhiteSpace(request.LeaseOwner))
            throw new ArgumentException("A lease owner is required.", nameof(request.LeaseOwner));
        if (request.LeaseDuration <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(request.LeaseDuration));

        var now = DateTime.UtcNow;
        // A live claim cannot be reclaimed, including by another loop using the same owner.
        // Failed attempts release the claim atomically when scheduling their retry.
        var candidates = await context.Set<OutboxEntity>()
            .Where(x => x.Status == "pending" && x.NextAttemptUtc <= request.DueBeforeUtc && (x.LeaseOwner == null || x.LeaseExpiresUtc == null || x.LeaseExpiresUtc <= now))
            .OrderBy(x => x.NextAttemptUtc).ThenBy(x => x.Id).Take(request.BatchSize)
            .ToListAsync(ct).ConfigureAwait(false);
        var winners = new List<OutboxClaim>();
        foreach (var row in candidates)
        {
            row.LeaseOwner = request.LeaseOwner;
            row.LeaseExpiresUtc = now + request.LeaseDuration;
            row.FencingVersion++;
            try
            {
                await context.SaveChangesAsync(ct).ConfigureAwait(false);
                winners.Add(new OutboxClaim(row.Id.ToString(), row.TenantScope, row.FencingVersion, row.LeaseOwner, new DateTimeOffset(row.LeaseExpiresUtc.Value)));
            }
            catch (DbUpdateConcurrencyException)
            {
                context.Entry(row).State = EntityState.Detached;
            }
        }
        return winners;
    }

    internal static async Task<bool> CompleteClaimAsync(DbContext context, OutboxClaim claim, CancellationToken ct)
    {
        var id = Guid.Parse(claim.EntryId);
        var publishedUtc = DateTime.UtcNow;
        var updated = await context.Set<OutboxEntity>()
            .Where(x => x.Id == id && x.Status == "pending" && x.LeaseOwner == claim.LeaseOwner &&
                x.FencingVersion == claim.FencingVersion && x.LeaseExpiresUtc > DateTime.UtcNow)
            .ExecuteUpdateAsync(updates => updates
                .SetProperty(x => x.Status, "delivered")
                .SetProperty(x => x.PublishedUtc, publishedUtc), ct)
            .ConfigureAwait(false);
        var tracked = context.ChangeTracker.Entries<OutboxEntity>().FirstOrDefault(entry => entry.Entity.Id == id);
        if (tracked is not null)
            tracked.State = EntityState.Detached;
        return updated == 1;
    }
}
internal static class EfOutboxClaimDialectSelector
{
    public static IEfOutboxClaimDialect Select(DbContext context, OpenConnectOutboxClaimStrategy strategy)
    {
        if (strategy is OpenConnectOutboxClaimStrategy.Auto or OpenConnectOutboxClaimStrategy.OptimisticConcurrency)
            return new OptimisticConcurrencyClaimDialect();
        if (strategy == OpenConnectOutboxClaimStrategy.ProviderOptimized && context.Database.ProviderName?.Contains("Sqlite", StringComparison.OrdinalIgnoreCase) == true)
            return new SqliteClaimDialect();
        throw new InvalidOperationException($"{OpenConnect.Abstractions.ErrorCodes.EfProviderUnsupported}: provider-optimized outbox claims are unavailable for this EF provider.");
    }
}
