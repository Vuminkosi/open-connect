using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Abstractions;
using OpenConnect.Docs.AssistantHost.Identity;
using OpenConnect.Docs.Cloud;
using OpenConnect.Hosting.AspNetCore.Execution;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class ProductionAuthenticationAuthorityTests
{
    [Fact]
    public void CloudIssuedWireFormatIsAcceptedByApplicationIdentityExchange()
    {
        const string signingKey = "a-unique-signing-key-at-least-32-bytes";
        var tenant = Guid.NewGuid();
        var principal = new PrincipalId(Ulid.NewUlid());
        var expiry = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        var wire = new ApplicationGrantWire("token", tenant.ToString("D"),
            OpenConnect.Privacy.CloudTenantIdentity.ToHostTenantId(tenant).Value.ToString(),
            Guid.NewGuid().ToString("D"), principal.Value.ToString(), null, "docs.assistant", expiry);
        var token = ApplicationGrantToken.Sign(System.Text.Encoding.UTF8.GetBytes(signingKey), wire);
        var exchange = new ProductionIdentityExchange(signingKey, new InMemoryIdentityRevocationStore());
        Assert.True(exchange.TryValidate(token, out var grant));
        Assert.Equal(principal, grant!.PrincipalId);
        Assert.Equal(wire.ApplicationId, grant.ApplicationId);
        Assert.Equal(expiry, grant.ExpiresAtUtc.ToUnixTimeSeconds());
    }

    [Fact]
    public void RevocationIsBoundToTenantAndApplication()
    {
        var store = new InMemoryIdentityRevocationStore();
        var exchange = new ProductionIdentityExchange("a-unique-signing-key-at-least-32-bytes", store);
        var firstTenant = Guid.NewGuid();
        var secondTenant = Guid.NewGuid();
        var principal = new PrincipalId(Ulid.NewUlid());
        var expires = DateTimeOffset.UtcNow.AddMinutes(5);
        var original = exchange.IssueToken(firstTenant, "application-a", principal, "voice", expires, "same-device", "same-token");
        var otherTenant = exchange.IssueToken(secondTenant, "application-a", principal, "voice", expires, "same-device", "same-token");
        var otherApp = exchange.IssueToken(firstTenant, "application-b", principal, "voice", expires, "same-device", "same-token");
        store.RevokeDevice(firstTenant, "application-a", "same-device");
        Assert.False(exchange.TryValidate(original, out _));
        Assert.True(exchange.TryValidate(otherTenant, out _));
        Assert.True(exchange.TryValidate(otherApp, out _));
        store.RevokeToken(firstTenant, "application-b", "same-token");
        Assert.False(exchange.TryValidate(otherApp, out _));
        Assert.True(exchange.TryValidate(otherTenant, out _));
    }

    [Fact]
    public async Task GrantRevokedDuringAuthorityCheckIsRejected()
    {
        var revocations = new SharedRevocations();
        var authority = new GrantAuthority { OnAuthorize = () => revocations.Revoked = true };
        var exchange = new ProductionIdentityExchange("a-unique-signing-key-at-least-32-bytes", revocations);
        var token = exchange.IssueToken(Guid.NewGuid(), "app-1", new PrincipalId(Ulid.NewUlid()),
            "docs.assistant", DateTimeOffset.UtcNow.AddMinutes(5));

        Assert.False((await AuthenticateAsync(exchange, revocations, authority, token)).Succeeded);
    }

    [Fact]
    public async Task GrantExpiredDuringAuthorityCheckIsRejected()
    {
        var revocations = new SharedRevocations();
        var clock = new AdjustableTimeProvider();
        var authority = new GrantAuthority { OnAuthorize = () => clock.Now = clock.Now.AddMinutes(2) };
        var exchange = new ProductionIdentityExchange("a-unique-signing-key-at-least-32-bytes", revocations, clock);
        var token = exchange.IssueToken(Guid.NewGuid(), "app-1", new PrincipalId(Ulid.NewUlid()),
            "docs.assistant", clock.Now.AddMinutes(1));

        Assert.False((await AuthenticateAsync(exchange, revocations, authority, token)).Succeeded);
    }

    [Fact]
    public async Task SignedGrantRequiresSharedRevocationAndCurrentRouteAuthorization()
    {
        var revocations = new SharedRevocations();
        var authority = new GrantAuthority();
        var exchange = new ProductionIdentityExchange("a-unique-signing-key-at-least-32-bytes", revocations);
        var token = exchange.IssueToken(Guid.NewGuid(), "app-1", new PrincipalId(Ulid.NewUlid()),
            "docs.assistant", DateTimeOffset.UtcNow.AddMinutes(5));

        Assert.False((await AuthenticateAsync(exchange, new InMemoryIdentityRevocationStore(), authority, token)).Succeeded);
        Assert.False((await AuthenticateAsync(exchange, new SharedRevocations(), authority, token)).Succeeded);
        Assert.False((await AuthenticateAsync(exchange, revocations, null, token)).Succeeded);
        Assert.False((await AuthenticateAsync(exchange, revocations, authority, token, "/denied")).Succeeded);
        var accepted = await AuthenticateAsync(exchange, revocations, authority, token, "/allowed");
        Assert.True(accepted.Succeeded);
        Assert.Equal("docs.assistant", accepted.Principal!.FindFirst("scope")!.Value);
        Assert.Equal("app-1", accepted.Principal.FindFirst("application_id")!.Value);
        authority.Throw = true;
        Assert.False((await AuthenticateAsync(exchange, revocations, authority, token)).Succeeded);
        var failingRevocations = new FailingRevocations();
        var unavailableExchange = new ProductionIdentityExchange("a-unique-signing-key-at-least-32-bytes", failingRevocations);
        Assert.False((await AuthenticateAsync(unavailableExchange, failingRevocations, authority, token)).Succeeded);
    }

    private static async Task<AuthenticateResult> AuthenticateAsync(ProductionIdentityExchange exchange,
        IIdentityRevocationStore revocations, IProductionGrantAuthority? authority, string token, string path = "/allowed")
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton(exchange);
        services.AddSingleton(revocations);
        if (authority is not null)
            services.AddSingleton(authority);
        services.AddAuthentication(ProductionAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, ProductionAuthenticationHandler>(ProductionAuthenticationHandler.SchemeName, _ => { });
        using var provider = services.BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Path = path;
        context.Request.Headers.Authorization = "Bearer " + token;
        return await context.AuthenticateAsync(ProductionAuthenticationHandler.SchemeName);
    }

    private sealed class SharedRevocations : ISharedIdentityRevocationStore
    {
        public bool Revoked { get; set; }
        public bool IsRevoked(Guid tenantId, string applicationId, string tokenId, string? deviceId) => Revoked;
        public void RevokeToken(Guid tenantId, string applicationId, string tokenId) { }
        public void RevokeDevice(Guid tenantId, string applicationId, string deviceId) { }
    }

    private sealed class GrantAuthority : IProductionGrantAuthority
    {
        public ValueTask<bool> IsReadyAsync(CancellationToken cancellationToken) => ValueTask.FromResult(true);
        public bool Throw { get; set; }
        public Action? OnAuthorize { get; set; }
        public ValueTask<bool> IsAuthorizedAsync(ScopedIdentityGrant grant, HttpContext context, CancellationToken cancellationToken)
        {
            if (Throw)
                throw new InvalidOperationException("unavailable");
            OnAuthorize?.Invoke();
            return ValueTask.FromResult(context.Request.Path == "/allowed" && grant.Scope == "docs.assistant");
        }
        public ValueTask<bool> IsTaskAuthorizedAsync(ScopedIdentityGrant grant, HostTaskExecution task, CancellationToken cancellationToken) =>
            ValueTask.FromResult(false);
    }

    private sealed class AdjustableTimeProvider : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FailingRevocations : ISharedIdentityRevocationStore
    {
        public bool IsRevoked(Guid tenantId, string applicationId, string tokenId, string? deviceId) => throw new InvalidOperationException("store unavailable");
        public void RevokeToken(Guid tenantId, string applicationId, string tokenId) => throw new NotSupportedException();
        public void RevokeDevice(Guid tenantId, string applicationId, string deviceId) => throw new NotSupportedException();
    }
}
