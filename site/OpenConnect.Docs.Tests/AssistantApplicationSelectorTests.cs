using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Docs.Cloud;
using OpenConnect.Docs.Components;
using OpenConnect.Docs.Services;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class AssistantApplicationSelectorTests : BunitContext
{
    [Fact]
    public void SelectionRequiresAuthorizedTenantAndResetsOnSignOut()
    {
        var authentication = new TestAuthentication("user");
        var store = new TenantStore();
        Configure(authentication, store, "succeeded");
        var changes = new List<bool>();
        var component = Render<AssistantApplicationSelector>(parameters => parameters.Add(item => item.ConnectionChanged, value => changes.Add(value)));
        component.WaitForAssertion(() => Assert.Contains("Authorized tenant", component.Markup));
        Assert.DoesNotContain("Developer tenant", component.Markup);
        component.Find("#assistant-tenant").Change(store.Tenant.ToString());
        component.WaitForAssertion(() => Assert.Contains("Sample application", component.Markup));
        component.Find("#assistant-application").Change(store.Application.ToString());
        component.Find("button").Click();
        component.WaitForAssertion(() => Assert.Contains(true, changes));
        Assert.Contains("Assistant application: Sample application", component.Markup);
        authentication.Change(null);
        component.WaitForAssertion(() => Assert.Contains("Sign in to select", component.Markup));
        Assert.False(changes[^1]);
    }

    [Fact]
    public void DeniedGrantDoesNotConnectComposer()
    {
        var authentication = new TestAuthentication("user");
        var store = new TenantStore();
        Configure(authentication, store, "forbidden");
        var changes = new List<bool>();
        var component = Render<AssistantApplicationSelector>(parameters => parameters.Add(item => item.ConnectionChanged, value => changes.Add(value)));
        component.WaitForAssertion(() => Assert.Contains("Authorized tenant", component.Markup));
        component.Find("#assistant-tenant").Change(store.Tenant.ToString());
        component.WaitForAssertion(() => Assert.Contains("Sample application", component.Markup));
        component.Find("#assistant-application").Change(store.Application.ToString());
        component.Find("button").Click();
        component.WaitForAssertion(() => Assert.Contains("could not be connected", component.Markup));
        Assert.DoesNotContain(true, changes);
    }

    private void Configure(TestAuthentication authentication, TenantStore store, string result)
    {
        Services.AddSingleton<AuthenticationStateProvider>(authentication);
        Services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["OpenConnect:Cloud:Identity:Authority"] = "https://issuer.example/" }).Build());
        Services.AddSingleton(new CloudControlPlaneService(store));
        Services.AddScoped(_ => new DocumentationAssistantGrantSession(authentication, "https://issuer.example/", TimeProvider.System,
            (subject, tenant, application, cancellation) => Task.FromResult(new CloudApplicationGrantIssueResult(result, "token", DateTimeOffset.UtcNow.AddMinutes(2)))));
    }

    private sealed class TestAuthentication(string? subject) : AuthenticationStateProvider
    {
        private string? _subject = subject;
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(State());
        internal void Change(string? subject) { _subject = subject; NotifyAuthenticationStateChanged(Task.FromResult(State())); }
        private AuthenticationState State() => new(new ClaimsPrincipal(_subject is null ? new ClaimsIdentity() :
            new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, _subject), new Claim(CloudIdentity.IssuerClaim, "https://issuer.example/", ClaimValueTypes.String, "OpenConnect.Cloud")], "test")));
    }

    private sealed class TenantStore : ICloudTenantStore
    {
        internal Guid Tenant { get; } = Guid.NewGuid();
        internal Guid Application { get; } = Guid.NewGuid();
        public Task<IReadOnlyList<CloudTenantSummary>> GetTenantsAsync(CloudSubject subject, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CloudTenantSummary>>([new(Tenant, "Authorized tenant", "Owner", DateTimeOffset.UtcNow),
                new(Guid.NewGuid(), "Developer tenant", "Developer", DateTimeOffset.UtcNow)]);
        public Task<IReadOnlyList<CloudApplicationSummary>?> GetApplicationsAsync(CloudSubject subject, Guid tenantId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CloudApplicationSummary>?>([new(Application, Tenant, "Sample application", "Production", DateTimeOffset.UtcNow)]);
        public Task<CloudTenantSummary> CreateTenantAsync(CloudSubject subject, string name, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<IReadOnlyList<CloudMemberSummary>?> GetMembersAsync(CloudSubject subject, Guid tenantId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<CloudMemberChangeResult> ChangeMemberAsync(CloudSubject actor, Guid tenantId, CloudSubject target, string? role, int expectedRevision, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<(CloudApplicationSummary? Application, bool Forbidden)> CreateApplicationAsync(CloudSubject subject, Guid tenantId, string name, string environment, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
