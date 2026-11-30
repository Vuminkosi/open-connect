using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Docs.AssistantHost.Identity;
using OpenConnect.Hosting.AspNetCore.Execution;
using OpenConnect.Privacy;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class ProductionDeviceEnrollmentAuthorizerTests
{
    [Fact]
    public async Task RequiresExactIdentityRouteAndLiveStepUpAuthority()
    {
        var cloud = Guid.NewGuid();
        var tenant = CloudTenantIdentity.ToHostTenantId(cloud);
        var app = Guid.NewGuid().ToString("D");
        var principal = new PrincipalId(Ulid.NewUlid());
        var expiry = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds().ToString();
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = "/openconnect/v1/devices/enrollment";
        context.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tenant_id", tenant.Value.ToString()), new Claim("cloud_tenant_id", cloud.ToString("D")),
            new Claim("application_id", app), new Claim(ClaimTypes.NameIdentifier, principal.Value.ToString()),
            new Claim("scope", "docs.assistant"), new Claim("token_id", "token"), new Claim("exp", expiry)
        ], ProductionAuthenticationHandler.SchemeName));
        var authority = new Authority { Allowed = true };
        var revocations = new Revocations();
        var authorizer = new ProductionDeviceEnrollmentAuthorizer(new HttpContextAccessor { HttpContext = context }, authority, revocations, TimeProvider.System);
        Assert.True((await authorizer.AuthorizeInitiateAsync(tenant, app, principal)).Allowed);
        Assert.False((await authorizer.AuthorizeInitiateAsync(tenant, Guid.NewGuid().ToString("D"), principal)).Allowed);
        Assert.False((await authorizer.AuthorizeConfirmAsync(tenant, app, principal, new EnrollmentId(Ulid.NewUlid()))).Allowed);
        authority.Allowed = false;
        Assert.False((await authorizer.AuthorizeInitiateAsync(tenant, app, principal)).Allowed);
        authority.Allowed = true;
        revocations.Revoked = true;
        Assert.False((await authorizer.AuthorizeInitiateAsync(tenant, app, principal)).Allowed);
    }

    private sealed class Revocations : ISharedIdentityRevocationStore
    {
        public bool Revoked { get; set; }
        public bool IsRevoked(Guid tenantId, string applicationId, string tokenId, string? deviceId) => Revoked;
        public void RevokeToken(Guid tenantId, string applicationId, string tokenId) => Revoked = true;
        public void RevokeDevice(Guid tenantId, string applicationId, string deviceId) => Revoked = true;
    }

    private sealed class Authority : IProductionGrantAuthority
    {
        public bool Allowed { get; set; }
        public ValueTask<bool> IsReadyAsync(CancellationToken cancellationToken) => ValueTask.FromResult(true);
        public ValueTask<bool> IsAuthorizedAsync(ScopedIdentityGrant grant, HttpContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Allowed);
        public ValueTask<bool> IsTaskAuthorizedAsync(ScopedIdentityGrant grant, HostTaskExecution task, CancellationToken cancellationToken) => ValueTask.FromResult(false);
    }
}
