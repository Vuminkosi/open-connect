namespace OpenConnect.Persistence.EFCore.Outbox;

/// <summary>Dispatches a bounded batch of committed rows using per-row leases and fencing.</summary>
public interface IClaimedOutboxDispatcher
{
    /// <summary>Claims due rows, publishes them, and marks only acknowledged, still-owned claims delivered.</summary>
    Task<int> DispatchAsync(string leaseOwner, int batchSize, TimeSpan leaseDuration, int maxAttempts, CancellationToken cancellationToken = default);
}
