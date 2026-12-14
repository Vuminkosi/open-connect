using Microsoft.EntityFrameworkCore;
using OpenConnect.Docs.Cloud;

namespace OpenConnect.Docs.Tests;

// Cloud PostgreSQL tests share one database and run serially; restore catalog
// fields changed by a test even when its assertions fail.
internal sealed class CloudCapabilityTestState(
    IDbContextFactory<CloudControlPlaneDbContext> factory,
    string capabilityId,
    string availability,
    string regions,
    bool regionsVerified) : IAsyncDisposable
{
    public static async Task<CloudCapabilityTestState> CaptureAsync(
        IDbContextFactory<CloudControlPlaneDbContext> factory, string capabilityId)
    {
        await using var db = await factory.CreateDbContextAsync();
        var capability = await db.Capabilities.AsNoTracking().SingleAsync(item => item.Id == capabilityId);
        return new(factory, capabilityId, capability.PlatformAvailability, capability.AllowedRegions,
            capability.AllowedRegionsVerified);
    }

    public async ValueTask DisposeAsync()
    {
        await using var db = await factory.CreateDbContextAsync();
        await db.Capabilities.Where(item => item.Id == capabilityId).ExecuteUpdateAsync(update => update
            .SetProperty(item => item.PlatformAvailability, availability)
            .SetProperty(item => item.AllowedRegions, regions)
            .SetProperty(item => item.AllowedRegionsVerified, regionsVerified));
    }
}
