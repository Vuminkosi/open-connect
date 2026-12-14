using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenConnect.Persistence.EFCore.Configuration;
using OpenConnect.Persistence.EFCore.Providers;

namespace OpenConnect.Persistence.EFCore.Outbox;

internal sealed class ClaimedOutboxDispatcher<TContext>(
    TContext context,
    IOptions<OpenConnectEfOptions> options,
    ICommittedOutboxPublisher publisher) : IClaimedOutboxDispatcher where TContext : DbContext
{
    public Task<int> DispatchAsync(string leaseOwner, int batchSize, TimeSpan leaseDuration, int maxAttempts, CancellationToken cancellationToken = default) =>
        new EfOutboxDispatcher().ExecuteBatchAsync(context, options.Value.OutboxClaimStrategy,
            new OutboxClaimRequest(batchSize, DateTime.UtcNow, leaseOwner, leaseDuration), publisher, maxAttempts, cancellationToken);
}
