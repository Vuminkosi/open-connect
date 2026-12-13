using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Docs.AssistantHost.Identity;
using OpenConnect.Docs.AssistantHost.Execution;
using OpenConnect.Docs.AssistantHost.Sessions;
using OpenConnect.Hosting.AspNetCore.Messaging;
using OpenConnect.Persistence.EFCore.Context;

namespace OpenConnect.Docs.AssistantHost;

internal static class ProductionReadiness
{
    internal static async Task<bool> IsReadyAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        await GetFailureReasonAsync(services, cancellationToken).ConfigureAwait(false) is null;

    // Only stable, nonsecret reason codes are returned; dependency errors remain fail-closed.
    internal static async Task<string?> GetFailureReasonAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        using var scope = services.CreateScope();
        var provider = scope.ServiceProvider;
        try
        {
            if (provider.GetService<IIdentityRevocationStore>() is not ISharedIdentityRevocationStore)
                return "identity_revocation_unavailable";
            if (!await IsGrantAuthorityReadyAsync(provider, cancellationToken).ConfigureAwait(false))
                return "grant_authority_unavailable";
            // Enrollment, messaging, delivery, and worker gates apply only when messaging is enabled.
            // The production host defaults messaging to disabled because the complete messaging service
            // set (including the composite event replay store) is not registered yet.
            if (IsMessagingEnabled(provider))
            {
                if (!HasEnrollmentServices(provider))
                    return "device_enrollment_unavailable";
                if (!HasMessagingServices(provider))
                    return "messaging_services_unavailable";
                if (!IsMessagingDeliveryReady(provider))
                    return "messaging_delivery_unavailable";
                if (!await IsMessagingWorkerReadyAsync(provider, cancellationToken).ConfigureAwait(false))
                    return "messaging_worker_unavailable";
            }
            if (!await IsReasoningReadyAsync(provider, cancellationToken).ConfigureAwait(false))
                return "reasoning_unavailable";
            if (provider.GetService<INativeAgentSessionStore>() is null or LocalNativeSessionStore)
                return "session_store_unavailable";
            if (provider.GetService<OpenConnectDbContext>() is not { } db ||
                !await db.Database.CanConnectAsync(cancellationToken).ConfigureAwait(false))
                return "database_unavailable";
            if (!db.Database.GetMigrations().Any() ||
                (await db.Database.GetPendingMigrationsAsync(cancellationToken).ConfigureAwait(false)).Any())
                return "database_migrations_unavailable";
            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { return "readiness_dependency_unavailable"; }
    }

    internal static async ValueTask<bool> IsGrantAuthorityReadyAsync(IServiceProvider provider, CancellationToken cancellationToken)
    {
        try
        {
            return provider.GetService<IProductionGrantAuthority>() is { } authority &&
                await authority.IsReadyAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    internal static async ValueTask<bool> IsReasoningReadyAsync(IServiceProvider provider, CancellationToken cancellationToken)
    {
        if (provider.GetService<IDocumentationTaskChatProvider>() is not IProductionTaskChatProvider client)
            return false;
        return await client.IsReadyAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static bool HasEnrollmentServices(IServiceProvider provider) =>
        IsMessagingEnabled(provider) &&
        provider.GetService<IOptions<MessagingHostingOptions>>()?.Value.UseAuthenticatedApplicationId == true &&
        provider.GetService<IDeviceEnrollmentStore>() is IAtomicDeviceRevocationStore &&
        provider.GetService<IDeviceEnrollmentAuthorizer>() is not null &&
        provider.GetService<IMessagingCryptoProvider>() is not null &&
        provider.GetService<IMobileTokenIssuer>() is ProductionMobileTokenIssuer &&
        provider.GetService<IDeviceEnrollmentCoordinator>() is ProductionAtomicEnrollmentCoordinator;

    internal static bool IsMessagingEnabled(IServiceProvider provider) =>
        provider.GetService<IOptions<MessagingHostingOptions>>()?.Value.Enabled == true;

    internal static bool IsMessagingDeliveryReady(IServiceProvider provider) =>
        provider.GetService<ProductionMessagingNatsBridge>() is { IsReady: true };

    internal static async ValueTask<bool> IsMessagingWorkerReadyAsync(IServiceProvider provider, CancellationToken cancellationToken)
    {
        try
        {
            return provider.GetService<IMessagingWorkerClient>() is { } worker &&
                (await worker.CheckReadinessAsync(cancellationToken).ConfigureAwait(false)).IsReady;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    internal static bool HasMessagingServices(IServiceProvider provider)
    {
        var options = provider.GetService<IOptions<MessagingHostingOptions>>()?.Value;
        return options is { Enabled: true, UseAuthenticatedApplicationId: true, RequireRealtimeCredentialValidation: true, CursorSigningKey.Length: >= 32 } &&
            provider.GetService<IMessagingConversationStore>() is IAtomicMessagingCommitStore &&
            provider.GetService<IMessagingAuthorizer>() is ProductionMessagingAuthorizer &&
            provider.GetService<IMessagingRecipientResolver>() is ProductionMessagingRecipientResolver &&
            provider.GetService<IMessagingCoordinator>() is not null &&
            provider.GetService<IMessagingRealtimeCredentialValidator>() is ProductionMessagingRealtimeCredentialValidator &&
            provider.GetService<IMessagingWebSocketTicketService>() is IMessagingAuthenticatedWebSocketTicketService &&
            provider.GetService<IMessagingRealtimeHub>() is not null &&
            provider.GetService<IMessagingWorkerClient>() is not null &&
            provider.GetService<IMessagingEventReplayStore>() is not null &&
            provider.GetService<IMessagingCompositeEventReplayStore>() is not null &&
            provider.GetService<IMessagingKeyPackageStore>() is ProductionMessagingKeyPackageStore &&
            provider.GetService<IMessagingPushRegistrationStore>() is ProductionMessagingPushRegistrationStore &&
            provider.GetService<IMessagingAttachmentReservationStore>() is ProductionAttachmentReservationStore &&
            provider.GetService<IMessagingAttachmentStore>() is not null;
    }
}
