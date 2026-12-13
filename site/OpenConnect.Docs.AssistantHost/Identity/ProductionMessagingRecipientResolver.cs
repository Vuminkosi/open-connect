using System.Globalization;
using System.Security.Claims;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Privacy;

namespace OpenConnect.Docs.AssistantHost.Identity;

internal sealed class ProductionMessagingRecipientResolver(IHttpContextAccessor accessor, IMessagingAuthorizer authorizer,
    CloudProductionGrantAuthority authority) : IMessagingRecipientResolver
{
    public async ValueTask<MessagingActor?> ResolveHumanAsync(TenantId tenantId, string applicationId, PrincipalId principalId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var context = accessor.HttpContext;
        var user = context?.User;
        if (context is null || user?.Identity?.IsAuthenticated != true ||
            user.Identity.AuthenticationType != ProductionAuthenticationHandler.SchemeName || principalId == default ||
            !Guid.TryParseExact(user.FindFirstValue("cloud_tenant_id"), "D", out var cloudId) || cloudId == Guid.Empty ||
            CloudTenantIdentity.ToHostTenantId(cloudId) != tenantId || user.FindFirstValue("application_id") != applicationId ||
            !long.TryParse(user.FindFirstValue("exp"), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return null;
        try
        {
            var requester = new PrincipalId(Ulid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!));
            var device = new DeviceId(Ulid.Parse(user.FindFirstValue("device_id")!));
            var actor = new MessagingActor(tenantId, applicationId, ParticipantKind.Human, requester, DeviceId: device);
            var grant = new ScopedIdentityGrant(user.FindFirstValue("token_id")!, cloudId, tenantId, applicationId, requester,
                device.Value.ToString(), user.FindFirstValue("scope")!, DateTimeOffset.FromUnixTimeSeconds(seconds));
            if (!(await authorizer.AuthorizeAsync(actor, MessagingPermission.Discover, cancellationToken: cancellationToken).ConfigureAwait(false)).Allowed ||
                !await authority.IsMessagingRecipientAsync(grant, context, principalId, cancellationToken).ConfigureAwait(false) ||
                !(await authorizer.AuthorizeAsync(actor, MessagingPermission.Discover, cancellationToken: cancellationToken).ConfigureAwait(false)).Allowed)
                return null;
            return new MessagingActor(tenantId, applicationId, ParticipantKind.Human, principalId);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return null; }
    }

    public ValueTask<MessagingActor?> ResolveAgentAsync(TenantId tenantId, string applicationId, AgentId agentId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<MessagingActor?>(null);
    }
}
