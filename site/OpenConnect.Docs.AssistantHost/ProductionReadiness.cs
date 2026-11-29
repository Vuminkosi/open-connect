using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Docs.AssistantHost.Identity;
using OpenConnect.Docs.AssistantHost.Sessions;
using OpenConnect.Hosting.AspNetCore.Messaging;
using OpenConnect.Persistence.EFCore.Context;

namespace OpenConnect.Docs.AssistantHost;

// The client used for execution must implement tenant/application admission, privacy,
// usage settlement and recovery, and probe its actual dependencies before reporting ready.
internal interface IProductionReasoningClient : IChatClient
{
    ValueTask<bool> IsReadyAsync(CancellationToken cancellationToken);
}

internal static class ProductionReadiness
{
    internal static async Task<bool> IsReadyAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        using var scope = services.CreateScope();
        var provider = scope.ServiceProvider;
        try
        {
            // A local empty revocation list is not an identity authority and is lost on restart.
            if (provider.GetService<IIdentityRevocationStore>() is not ISharedIdentityRevocationStore ||
                provider.GetService<IProductionGrantAuthority>() is null ||
                !HasEnrollmentServices(provider) ||
                !await IsReasoningReadyAsync(provider, cancellationToken).ConfigureAwait(false) ||
                provider.GetService<INativeAgentSessionStore>() is null or LocalNativeSessionStore ||
                provider.GetService<OpenConnectDbContext>() is not { } db)
                return false;
            if (!await db.Database.CanConnectAsync(cancellationToken).ConfigureAwait(false) || !db.Database.GetMigrations().Any())
                return false;
            return !(await db.Database.GetPendingMigrationsAsync(cancellationToken).ConfigureAwait(false)).Any();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { return false; }
    }

    internal static async ValueTask<bool> IsReasoningReadyAsync(IServiceProvider provider, CancellationToken cancellationToken)
    {
        if (provider.GetService<IChatClient>() is not IProductionReasoningClient client)
            return false;
        return await client.IsReadyAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static bool HasEnrollmentServices(IServiceProvider provider) =>
        IsMessagingEnabled(provider) &&
        provider.GetService<IDeviceEnrollmentStore>() is IAtomicDeviceRevocationStore &&
        provider.GetService<IMobileTokenIssuer>() is not null &&
        provider.GetService<IDeviceEnrollmentCoordinator>() is not null;

    internal static bool IsMessagingEnabled(IServiceProvider provider) =>
        provider.GetService<IOptions<MessagingHostingOptions>>()?.Value.Enabled == true;
}
