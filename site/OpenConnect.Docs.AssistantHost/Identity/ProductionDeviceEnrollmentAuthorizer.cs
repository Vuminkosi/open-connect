using System.Globalization;
using System.Security.Claims;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Privacy;

namespace OpenConnect.Docs.AssistantHost.Identity;

// Requires a currently authenticated desktop grant and a live, grant-bound
// recent-authentication decision from the cloud authority for every operation.
internal sealed class ProductionDeviceEnrollmentAuthorizer(IHttpContextAccessor accessor,
    IProductionGrantAuthority authority, IIdentityRevocationStore revocations, TimeProvider clock) : IDeviceEnrollmentAuthorizer
{
    public ValueTask<MessagingAuthorizationDecision> AuthorizeInitiateAsync(TenantId tenantId, string applicationId,
        PrincipalId principalId, CancellationToken cancellationToken = default) =>
        CheckAsync(tenantId, applicationId, principalId, "POST", "/openconnect/v1/devices/enrollment", cancellationToken);

    public ValueTask<MessagingAuthorizationDecision> AuthorizeConfirmAsync(TenantId tenantId, string applicationId,
        PrincipalId principalId, EnrollmentId enrollmentId, CancellationToken cancellationToken = default) =>
        CheckAsync(tenantId, applicationId, principalId, "POST", $"/openconnect/v1/devices/enrollment/{enrollmentId.Value}/confirm", cancellationToken);

    public ValueTask<MessagingAuthorizationDecision> AuthorizeRevokeAsync(TenantId tenantId, string applicationId,
        PrincipalId principalId, DeviceId deviceId, CancellationToken cancellationToken = default) =>
        CheckAsync(tenantId, applicationId, principalId, "DELETE", $"/openconnect/v1/devices/{deviceId.Value}", cancellationToken);

    private async ValueTask<MessagingAuthorizationDecision> CheckAsync(TenantId tenantId, string applicationId,
        PrincipalId principalId, string method, string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var context = accessor.HttpContext;
        var principal = context?.User;
        if (context is null || principal?.Identity?.IsAuthenticated != true ||
            principal.Identity.AuthenticationType != ProductionAuthenticationHandler.SchemeName ||
            context.Request.Method != method || context.Request.Path.Value != path ||
            revocations is not ISharedIdentityRevocationStore || tenantId == default || principalId == default ||
            !Single(principal, "tenant_id", out var tenantClaim) || tenantClaim != tenantId.Value.ToString() ||
            !Single(principal, ClaimTypes.NameIdentifier, out var principalClaim) || principalClaim != principalId.Value.ToString() ||
            !Single(principal, "application_id", out var appClaim) || appClaim != applicationId ||
            !Guid.TryParseExact(appClaim, "D", out var appId) || appId == Guid.Empty ||
            !Single(principal, "cloud_tenant_id", out var cloudClaim) || !Guid.TryParseExact(cloudClaim, "D", out var cloudId) || cloudId == Guid.Empty ||
            CloudTenantIdentity.ToHostTenantId(cloudId) != tenantId || !Single(principal, "token_id", out var tokenId) ||
            !Single(principal, "scope", out var scope) || scope != "docs.assistant" || principal.HasClaim(claim => claim.Type == "device_id") ||
            !Single(principal, "exp", out var expiryClaim) || !long.TryParse(expiryClaim, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return Denied();
        DateTimeOffset expiry;
        try
        { expiry = DateTimeOffset.FromUnixTimeSeconds(seconds); }
        catch (ArgumentOutOfRangeException) { return Denied(); }
        var grant = new ScopedIdentityGrant(tokenId, cloudId, tenantId, appClaim, principalId, null, scope, expiry);
        try
        {
            if (expiry <= clock.GetUtcNow() || revocations.IsRevoked(cloudId, appClaim, tokenId, null) ||
                !await authority.IsAuthorizedAsync(grant, context, cancellationToken).ConfigureAwait(false) ||
                expiry <= clock.GetUtcNow() || revocations.IsRevoked(cloudId, appClaim, tokenId, null))
                return Denied();
            return new MessagingAuthorizationDecision(true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { return Denied(); }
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

    private static MessagingAuthorizationDecision Denied() => new(false, "unauthorized", "Device authorization is unavailable.");
}
