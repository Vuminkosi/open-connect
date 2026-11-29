using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Abstractions;
using OpenConnect.Docs.AssistantHost.Identity;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class ProductionAuthenticationAuthorityTests
{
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
        if (authority is not null) services.AddSingleton(authority);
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
        public bool IsRevoked(string tokenId, string? deviceId) => false;
        public void RevokeToken(string tokenId) { }
        public void RevokeDevice(string deviceId) { }
    }

    private sealed class GrantAuthority : IProductionGrantAuthority
    {
        public bool Throw { get; set; }
        public ValueTask<bool> IsAuthorizedAsync(ScopedIdentityGrant grant, HttpContext context, CancellationToken cancellationToken)
        {
            if (Throw) throw new InvalidOperationException("unavailable");
            return ValueTask.FromResult(context.Request.Path == "/allowed" && grant.Scope == "docs.assistant");
        }
    }

    private sealed class FailingRevocations : ISharedIdentityRevocationStore
    {
        public bool IsRevoked(string tokenId, string? deviceId) => throw new InvalidOperationException("store unavailable");
        public void RevokeToken(string tokenId) => throw new NotSupportedException();
        public void RevokeDevice(string deviceId) => throw new NotSupportedException();
    }
}
