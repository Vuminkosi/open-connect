using System.Globalization;
using System.Security.Claims;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Privacy;

namespace OpenConnect.Docs.AssistantHost.Identity;

// This authorizer handles human device requests only. Agent and background
// workloads require their own authenticated authority and are denied here.
internal sealed class ProductionMessagingAuthorizer(IHttpContextAccessor accessor, IProductionGrantAuthority authority,
    IIdentityRevocationStore revocations, ProductionIdentityExchange exchange, IMessagingConversationStore conversations, TimeProvider clock) : IMessagingAuthorizer
{
    public async ValueTask<MessagingAuthorizationDecision> AuthorizeAsync(MessagingActor actor, MessagingPermission permission,
        ConversationId? conversationId = null, MessagingActor? target = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var context = accessor.HttpContext;
        var principal = context?.User;
        if (context is null || principal?.Identity?.IsAuthenticated != true ||
            principal.Identity.AuthenticationType != ProductionAuthenticationHandler.SchemeName || revocations is not ISharedIdentityRevocationStore ||
            !exchange.UsesRevocationStore(revocations) ||
            actor is null || actor.Kind != ParticipantKind.Human || actor.TenantId == default || actor.PrincipalId is not { } principalId ||
            principalId == default || actor.DeviceId is not { } deviceId || deviceId.Value == default || actor.AgentId is not null ||
            !Single(principal, "tenant_id", out var tenantClaim) || tenantClaim != actor.TenantId.Value.ToString() ||
            !Single(principal, ClaimTypes.NameIdentifier, out var principalClaim) || principalClaim != principalId.Value.ToString() ||
            !Single(principal, "application_id", out var app) || app != actor.ApplicationId ||
            !Guid.TryParseExact(app, "D", out var applicationId) || applicationId == Guid.Empty ||
            !Single(principal, "cloud_tenant_id", out var cloudClaim) || !Guid.TryParseExact(cloudClaim, "D", out var cloudId) || cloudId == Guid.Empty ||
            CloudTenantIdentity.ToHostTenantId(cloudId) != actor.TenantId ||
            !Single(principal, "device_id", out var deviceClaim) || deviceClaim != deviceId.Value.ToString() ||
            !Single(principal, "token_id", out var tokenId) || !Single(principal, "scope", out var scope) || scope != "messaging.device" ||
            !Single(principal, "exp", out var expiryClaim) || !long.TryParse(expiryClaim, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ||
            !Enum.IsDefined(permission) || permission == MessagingPermission.Approval ||
            target is not null && (target.TenantId != actor.TenantId || target.ApplicationId != app))
            return Denied();
        DateTimeOffset expiry;
        try
        { expiry = DateTimeOffset.FromUnixTimeSeconds(seconds); }
        catch (ArgumentOutOfRangeException) { return Denied(); }
        var grant = new ScopedIdentityGrant(tokenId, cloudId, actor.TenantId, app, principalId, deviceClaim, scope, expiry);
        try
        {
            long? membershipVersion = null;
            if (expiry <= clock.GetUtcNow() || revocations.IsRevoked(cloudId, app, tokenId, deviceClaim) ||
                !await authority.IsAuthorizedAsync(grant, context, cancellationToken).ConfigureAwait(false))
                return Denied();
            if (conversationId is null)
            {
                if (permission is not (MessagingPermission.Discover or MessagingPermission.Initiate or MessagingPermission.Send))
                    return Denied();
                if (permission == MessagingPermission.Send && target is not null &&
                    (target.Kind != ParticipantKind.Human || target.PrincipalId != principalId || target.AgentId is not null))
                    return Denied();
            }
            else
            {
                var conversation = await conversations.GetConversationAsync(actor.TenantId, conversationId.Value, cancellationToken).ConfigureAwait(false);
                if (conversation is null || conversation.TenantId != actor.TenantId || conversation.ApplicationId != app ||
                    conversation.ConversationId != conversationId.Value || conversation.State != ConversationState.Active)
                    return Denied();
                var member = conversation.Participants.SingleOrDefault(item => item.Kind == ParticipantKind.Human &&
                    item.PrincipalId == principalId && item.Status == ParticipantStatus.Active);
                if (member is null || permission == MessagingPermission.Invite && member.Role != ParticipantRole.Owner)
                    return Denied();
                if (permission == MessagingPermission.Send && target is not null && !IsActiveHumanTarget(conversation, target))
                    return Denied();
                membershipVersion = conversation.MembershipVersion;
            }
            if (expiry <= clock.GetUtcNow() || revocations.IsRevoked(cloudId, app, tokenId, deviceClaim) ||
                !await authority.IsAuthorizedAsync(grant, context, cancellationToken).ConfigureAwait(false))
                return Denied();
            if (conversationId is { } currentId)
            {
                var current = await conversations.GetConversationAsync(actor.TenantId, currentId, cancellationToken).ConfigureAwait(false);
                if (current is null || current.TenantId != actor.TenantId || current.ApplicationId != app || current.ConversationId != currentId ||
                    current.State != ConversationState.Active || current.MembershipVersion != membershipVersion ||
                    !current.Participants.Any(item => item.Kind == ParticipantKind.Human && item.PrincipalId == principalId &&
                        item.Status == ParticipantStatus.Active && (permission != MessagingPermission.Invite || item.Role == ParticipantRole.Owner)))
                    return Denied();
                if (permission == MessagingPermission.Send && target is not null && !IsActiveHumanTarget(current, target))
                    return Denied();
            }
            return expiry > clock.GetUtcNow() && !revocations.IsRevoked(cloudId, app, tokenId, deviceClaim)
                ? new MessagingAuthorizationDecision(true) : Denied();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return Denied(); }
    }

    private static bool IsActiveHumanTarget(ConversationRecord conversation, MessagingActor target) =>
        target.Kind == ParticipantKind.Human && target.PrincipalId is { } principal && principal != default && target.AgentId is null &&
        conversation.Participants.Any(item => item.Kind == ParticipantKind.Human && item.PrincipalId == principal && item.Status == ParticipantStatus.Active);

    private static bool Single(ClaimsPrincipal principal, string type, out string value)
    {
        value = string.Empty;
        var claims = principal.FindAll(type).ToArray();
        if (claims.Length != 1 || string.IsNullOrWhiteSpace(claims[0].Value) || claims[0].Value.Length > 512)
            return false;
        value = claims[0].Value;
        return true;
    }

    private static MessagingAuthorizationDecision Denied() => new(false, "unauthorized", "Messaging authorization is unavailable.");
}
