using System.Globalization;
using System.Security.Claims;
using OpenConnect.Abstractions;
using OpenConnect.Hosting.AspNetCore.Messaging;
using OpenConnect.Privacy;

namespace OpenConnect.Docs.AssistantHost.Identity;

internal sealed class ProductionMessagingRealtimeCredentialValidator(CloudProductionGrantAuthority authority,
    IIdentityRevocationStore revocations, ProductionIdentityExchange exchange, TimeProvider clock) : IMessagingRealtimeCredentialValidator
{
    public async ValueTask<bool> IsAuthorizedAsync(ClaimsPrincipal principal, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (principal?.Identity?.IsAuthenticated != true || principal.Identity.AuthenticationType != ProductionAuthenticationHandler.SchemeName ||
            revocations is not ISharedIdentityRevocationStore || !exchange.UsesRevocationStore(revocations) ||
            !Single(principal, "cloud_tenant_id", out var cloudText) || !Guid.TryParseExact(cloudText, "D", out var cloud) || cloud == Guid.Empty ||
            !Single(principal, "tenant_id", out var tenantText) || !Single(principal, "application_id", out var app) ||
            !Guid.TryParseExact(app, "D", out var application) || application == Guid.Empty ||
            !Single(principal, ClaimTypes.NameIdentifier, out var principalText) || !Single(principal, "device_id", out var deviceText) ||
            !Single(principal, "token_id", out var token) || !Single(principal, "scope", out var scope) || scope != "messaging.device" ||
            !Single(principal, "exp", out var expiryText) || !long.TryParse(expiryText, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return false;
        try
        {
            var hostTenant = CloudTenantIdentity.ToHostTenantId(cloud);
            var requester = Ulid.Parse(principalText);
            var device = Ulid.Parse(deviceText);
            var expiry = DateTimeOffset.FromUnixTimeSeconds(seconds);
            if (hostTenant.Value.ToString() != tenantText || requester == default || requester.ToString() != principalText ||
                device == default || device.ToString() != deviceText || expiry <= clock.GetUtcNow() ||
                revocations.IsRevoked(cloud, app, token, deviceText))
                return false;
            var grant = new ScopedIdentityGrant(token, cloud, hostTenant, app, new PrincipalId(requester), deviceText, scope, expiry);
            return await authority.IsDeviceGrantActiveAsync(grant, cancellationToken).ConfigureAwait(false) &&
                expiry > clock.GetUtcNow() && !revocations.IsRevoked(cloud, app, token, deviceText);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return false; }
    }

    private static bool Single(ClaimsPrincipal principal, string type, out string value)
    {
        value = string.Empty;
        var claims = principal.FindAll(type).ToArray();
        if (claims.Length != 1 || string.IsNullOrWhiteSpace(claims[0].Value) || claims[0].Value.Length > 512)
            return false;
        value = claims[0].Value;
        return true;
    }
}
