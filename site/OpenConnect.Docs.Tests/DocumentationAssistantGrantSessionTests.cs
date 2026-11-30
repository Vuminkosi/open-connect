using System.Security.Claims;
using System.Net;
using Microsoft.AspNetCore.Components.Authorization;
using OpenConnect.Docs.Cloud;
using OpenConnect.Docs.Services;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class DocumentationAssistantGrantSessionTests
{
    [Fact]
    public async Task SelectionAndAuthenticationFenceCachedGrant()
    {
        var authentication = new TestAuthentication("first");
        var calls = 0;
        using var session = new DocumentationAssistantGrantSession(authentication, "https://issuer.example/", TimeProvider.System,
            (subject, tenant, app, cancellation) =>
            {
                calls++;
                return Task.FromResult(new CloudApplicationGrantIssueResult("succeeded", $"{subject.SubjectId}:{tenant}:{app}", DateTimeOffset.UtcNow.AddMinutes(2)));
            });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.GetTokenAsync());
        var tenant = Guid.NewGuid();
        var application = Guid.NewGuid();
        await session.SelectAsync(tenant, application);
        var first = await session.GetTokenAsync();
        Assert.Equal(first, await session.GetTokenAsync());
        Assert.Equal(1, calls);
        await session.SelectAsync(tenant, Guid.NewGuid());
        Assert.NotEqual(first, await session.GetTokenAsync());
        authentication.Change("second");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.GetTokenAsync());
        await session.SelectAsync(tenant, application);
        Assert.StartsWith("second:", await session.GetTokenAsync());
        authentication.Change(null);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.SelectAsync(tenant, application));
    }

    [Fact]
    public async Task AuthenticationChangeDuringIssuanceDiscardsGrant()
    {
        var authentication = new TestAuthentication("first");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = new DocumentationAssistantGrantSession(authentication, "https://issuer.example/", TimeProvider.System,
            async (subject, tenant, app, cancellation) =>
            {
                started.SetResult();
                await release.Task.WaitAsync(cancellation);
                return new CloudApplicationGrantIssueResult("succeeded", "grant", DateTimeOffset.UtcNow.AddMinutes(2));
            });
        await session.SelectAsync(Guid.NewGuid(), Guid.NewGuid());
        var pending = session.GetTokenAsync();
        await started.Task;
        authentication.Change("second");
        release.SetResult();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => pending);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.GetTokenAsync());
    }

    [Fact]
    public async Task SelectionChangeDuringIssuanceDiscardsGrant()
    {
        var authentication = new TestAuthentication("first");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var session = new DocumentationAssistantGrantSession(authentication, "https://issuer.example/", TimeProvider.System,
            async (subject, tenant, app, cancellation) =>
            {
                started.SetResult();
                await release.Task.WaitAsync(cancellation);
                return new CloudApplicationGrantIssueResult("succeeded", "grant", DateTimeOffset.UtcNow.AddMinutes(2));
            });
        await session.SelectAsync(Guid.NewGuid(), Guid.NewGuid());
        var pending = session.GetTokenAsync();
        await started.Task;
        await session.SelectAsync(Guid.NewGuid(), Guid.NewGuid());
        release.SetResult();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => pending);
    }

    [Fact]
    public async Task UnavailableOrExpiredIssuanceNeverReturnsCredential()
    {
        var authentication = new TestAuthentication("first");
        using var session = new DocumentationAssistantGrantSession(authentication, "https://issuer.example/", TimeProvider.System,
            (subject, tenant, app, cancellation) => Task.FromResult(new CloudApplicationGrantIssueResult("succeeded", "expired", DateTimeOffset.UtcNow.AddMinutes(-1))));
        await session.SelectAsync(Guid.NewGuid(), Guid.NewGuid());
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => session.GetTokenAsync());
    }

    [Fact]
    public async Task GatewayHandlerLimitsCredentialToSelectedHttpsOriginAndApiPath()
    {
        var authentication = new TestAuthentication("first");
        using var session = new DocumentationAssistantGrantSession(authentication, "https://issuer.example/", TimeProvider.System,
            (subject, tenant, app, cancellation) => Task.FromResult(new CloudApplicationGrantIssueResult("succeeded", "grant", DateTimeOffset.UtcNow.AddMinutes(2))));
        await session.SelectAsync(Guid.NewGuid(), Guid.NewGuid());
        var transport = new CaptureHandler();
        using var handler = new DocumentationAssistantAuthorizationHandler(session, new Uri("https://gateway.example/openconnect/v1/")) { InnerHandler = transport };
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://gateway.example/openconnect/v1/") };
        using var success = await client.GetAsync("sessions");
        Assert.Equal(HttpStatusCode.OK, success.StatusCode);
        Assert.Equal("grant", transport.Bearer);
        foreach (var target in new[] { "https://other.example/openconnect/v1/sessions", "http://gateway.example/openconnect/v1/sessions",
            "https://gateway.example/openconnect/v10/sessions", "https://gateway.example/openconnect/v1/%2fadmin" })
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetAsync(target));
        Assert.Equal(1, transport.Calls);
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        internal int Calls { get; private set; }
        internal string? Bearer { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Bearer = request.Headers.Authorization?.Parameter;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed class TestAuthentication(string? subject) : AuthenticationStateProvider
    {
        private string? _subject = subject;
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(State());
        internal void Change(string? subject) { _subject = subject; NotifyAuthenticationStateChanged(Task.FromResult(State())); }
        private AuthenticationState State() => new(new ClaimsPrincipal(_subject is null
            ? new ClaimsIdentity() : new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, _subject)], "test")));
    }
}
