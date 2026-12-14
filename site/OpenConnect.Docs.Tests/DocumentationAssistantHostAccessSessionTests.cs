using System.Security.Claims;
using Microsoft.AspNetCore.Components.Authorization;
using OpenConnect.Docs.Cloud;
using OpenConnect.Docs.Services;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class DocumentationAssistantHostAccessSessionTests
{
    [Fact]
    public async Task AuthenticatedVisitorGetsGrantWithoutSelectionAndCachesIt()
    {
        var authentication = new TestAuthentication("first");
        var calls = 0;
        using var session = new DocumentationAssistantHostAccessSession(authentication, "https://issuer.example/", TimeProvider.System,
            cancellation =>
            {
                calls++;
                return Task.FromResult(new CloudApplicationGrantIssueResult("succeeded", "host-grant", DateTimeOffset.UtcNow.AddMinutes(2)));
            });
        var first = await session.GetTokenAsync();
        Assert.Equal("host-grant", first);
        Assert.Equal(1, calls);
        Assert.Equal(first, await session.GetTokenAsync());
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task UnauthenticatedVisitorCannotObtainHostGrant()
    {
        var authentication = new TestAuthentication(null);
        using var session = new DocumentationAssistantHostAccessSession(authentication, "https://issuer.example/", TimeProvider.System,
            cancellation => Task.FromResult(new CloudApplicationGrantIssueResult("succeeded", "host-grant", DateTimeOffset.UtcNow.AddMinutes(2))));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.GetTokenAsync());
    }

    [Fact]
    public async Task AuthenticationChangeDiscardsCachedGrant()
    {
        var authentication = new TestAuthentication("first");
        var calls = 0;
        using var session = new DocumentationAssistantHostAccessSession(authentication, "https://issuer.example/", TimeProvider.System,
            cancellation =>
            {
                calls++;
                return Task.FromResult(new CloudApplicationGrantIssueResult("succeeded", $"grant-{calls}", DateTimeOffset.UtcNow.AddMinutes(2)));
            });
        Assert.Equal("grant-1", await session.GetTokenAsync());
        authentication.Change("second");
        Assert.Equal("grant-2", await session.GetTokenAsync());
        Assert.Equal(2, calls);
        authentication.Change(null);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.GetTokenAsync());
    }

    [Fact]
    public async Task ExpiredOrUnavailableIssuanceNeverReturnsCredential()
    {
        var authentication = new TestAuthentication("first");
        using var session = new DocumentationAssistantHostAccessSession(authentication, "https://issuer.example/", TimeProvider.System,
            cancellation => Task.FromResult(new CloudApplicationGrantIssueResult("succeeded", "expired", DateTimeOffset.UtcNow.AddMinutes(-1))));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.GetTokenAsync());
    }

    private sealed class TestAuthentication(string? subject) : AuthenticationStateProvider
    {
        private string? _subject = subject;
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(State());
        internal void Change(string? subject) { _subject = subject; NotifyAuthenticationStateChanged(Task.FromResult(State())); }
        private AuthenticationState State() => new(new ClaimsPrincipal(_subject is null
            ? new ClaimsIdentity() : new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, _subject), new Claim(CloudIdentity.IssuerClaim, "https://issuer.example/", ClaimValueTypes.String, "OpenConnect.Cloud")], "test")));
    }
}
