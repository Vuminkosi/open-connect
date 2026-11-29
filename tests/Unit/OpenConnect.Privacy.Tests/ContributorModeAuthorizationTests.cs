using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.Privacy;
using OpenConnect.Privacy.Policy;
using Xunit;

namespace OpenConnect.Privacy.Tests;

public sealed class ContributorModeAuthorizationTests
{
    [Theory]
    [InlineData("meta-model-api", "muse-spark-1.3-contributor")]
    [InlineData("meta-model-api", "muse-voice-transcribe-1.0")]
    [InlineData(null, "muse-spark-1.3-contributor")]
    [InlineData(null, "muse-voice-transcribe-1.0")]
    [InlineData("cloud-muse", null)]
    public void DefaultOptions_FailClosedForContributorModeTargets(string? providerId, string? modelId)
    {
        var authorizer = new ContributorModeAuthorizer(Options.Create(new ContributorModeAuthorizationOptions()));
        var decision = authorizer.Evaluate(new ContributorModeAuthorizationRequest(
            Tenant: new TenantId(Ulid.NewUlid()),
            ProviderId: providerId,
            ModelId: modelId,
            PrivacyMode: FirewallMode.PolicyControlled,
            PrivacyEnabled: true,
            LocalProviderAvailable: false));

        Assert.False(decision.Allowed);
        Assert.Equal(ErrorCodes.PrivacyBlocked, decision.ErrorCode);
        Assert.Equal("contributor_mode_tenant_not_authorized", decision.Reason);
    }

    [Fact]
    public void ExplicitPerTenantAuthorization_AllowsListedTenantAndDeniesOthers()
    {
        var authorizedTenant = new TenantId(Ulid.NewUlid());
        var otherTenant = new TenantId(Ulid.NewUlid());

        var options = new ContributorModeAuthorizationOptions();
        options.AuthorizedTenantIds.Add(authorizedTenant.Value.ToString());
        var authorizer = new ContributorModeAuthorizer(Options.Create(options));

        var allowed = authorizer.Evaluate(new ContributorModeAuthorizationRequest(
            Tenant: authorizedTenant,
            ProviderId: ContributorModeModels.DefaultProviderId,
            ModelId: ContributorModeModels.DefaultInferenceModelId,
            PrivacyMode: FirewallMode.PolicyControlled,
            PrivacyEnabled: true));
        Assert.True(allowed.Allowed);
        Assert.Null(allowed.ErrorCode);
        Assert.Equal("contributor_mode_authorized", allowed.Reason);

        var denied = authorizer.Evaluate(new ContributorModeAuthorizationRequest(
            Tenant: otherTenant,
            ProviderId: ContributorModeModels.DefaultProviderId,
            ModelId: ContributorModeModels.DefaultInferenceModelId,
            PrivacyMode: FirewallMode.PolicyControlled,
            PrivacyEnabled: true));
        Assert.False(denied.Allowed);
        Assert.Equal(ErrorCodes.PrivacyBlocked, denied.ErrorCode);

        var emptyTenantDenied = authorizer.Evaluate(new ContributorModeAuthorizationRequest(
            Tenant: default,
            ProviderId: ContributorModeModels.DefaultProviderId,
            ModelId: ContributorModeModels.DefaultTranscriptionModelId,
            PrivacyMode: FirewallMode.PolicyControlled,
            PrivacyEnabled: true));
        Assert.False(emptyTenantDenied.Allowed);
        Assert.Equal(ErrorCodes.PrivacyBlocked, emptyTenantDenied.ErrorCode);
    }

    [Theory]
    [InlineData(FirewallMode.StrictLocal, false, ErrorCodes.PrivacyBlocked, "remote_egress_forbidden")]
    [InlineData(FirewallMode.StrictLocal, true, "remote_egress_forbidden", "strict_local_requires_approved_local_provider")]
    [InlineData(FirewallMode.LocalOnly, false, ErrorCodes.PrivacyBlocked, "remote_egress_forbidden")]
    [InlineData(FirewallMode.LocalOnly, true, "remote_egress_forbidden", "local_only_requires_approved_local_provider")]
    public void StrictLocalAndLocalOnly_NeverAllowExternalContributorModeEvenWhenTenantAuthorized(
        FirewallMode mode,
        bool localProviderAvailable,
        string expectedErrorCode,
        string expectedReason)
    {
        var tenant = new TenantId(Ulid.NewUlid());
        var options = new ContributorModeAuthorizationOptions { ContributorModeAuthorized = true };
        options.AuthorizedTenantIds.Add(tenant.Value.ToString());
        var authorizer = new ContributorModeAuthorizer(Options.Create(options));

        var decision = authorizer.Evaluate(new ContributorModeAuthorizationRequest(
            Tenant: tenant,
            ProviderId: ContributorModeModels.DefaultProviderId,
            ModelId: ContributorModeModels.DefaultInferenceModelId,
            PrivacyMode: mode,
            PrivacyEnabled: true,
            LocalProviderAvailable: localProviderAvailable));

        Assert.False(decision.Allowed);
        Assert.True(decision.RequireLocalProvider);
        Assert.Equal(expectedErrorCode, decision.ErrorCode);
        Assert.Equal(expectedReason, decision.Reason);
    }

    [Fact]
    public void NonContributorLocalTarget_IsNotBlockedByContributorAuthorization()
    {
        var authorizer = new ContributorModeAuthorizer(Options.Create(new ContributorModeAuthorizationOptions()));
        var decision = authorizer.Evaluate(new ContributorModeAuthorizationRequest(
            Tenant: new TenantId(Ulid.NewUlid()),
            ProviderId: "local-llama",
            ModelId: "llama-3.2-3b-local",
            PrivacyMode: FirewallMode.StrictLocal,
            PrivacyEnabled: true));

        Assert.True(decision.Allowed);
        Assert.False(decision.RequireLocalProvider);
        Assert.Null(decision.ErrorCode);
    }

    [Fact]
    public void EnsureHostPrivacyServices_RegistersContributorModeAuthorizer()
    {
        var services = new ServiceCollection();
        var tenant = new TenantId(Ulid.NewUlid());
        services.EnsureHostPrivacyServices(options => options.ContributorModeAuthorized = true);
        services.Configure<ContributorModeAuthorizationOptions>(options => options.AuthorizedTenantIds.Add(tenant.Value.ToString()));
        using var provider = services.BuildServiceProvider();

        var authorizer = provider.GetRequiredService<IContributorModeAuthorizer>();
        var decision = authorizer.Evaluate(new ContributorModeAuthorizationRequest(
            Tenant: tenant,
            ProviderId: ContributorModeModels.DefaultProviderId,
            ModelId: ContributorModeModels.DefaultInferenceModelId,
            PrivacyMode: FirewallMode.PolicyControlled,
            PrivacyEnabled: true));

        Assert.True(decision.Allowed);
    }

    [Fact]
    public void GlobalAuthorizationDoesNotAuthorizeUnlistedTenant()
    {
        var options = new ContributorModeAuthorizationOptions { ContributorModeAuthorized = true };
        var authorizer = new ContributorModeAuthorizer(Options.Create(options), Options.Create(new PrivacyOptions { ContributorModeAuthorized = true }));
        var decision = authorizer.Evaluate(new ContributorModeAuthorizationRequest(
            new TenantId(Ulid.NewUlid()), ContributorModeModels.DefaultProviderId,
            ContributorModeModels.DefaultInferenceModelId, FirewallMode.PolicyControlled));
        Assert.False(decision.Allowed);
    }
}
