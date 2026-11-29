using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.Core;
using OpenConnect.Core.Configuration;
using OpenConnect.Hosting.AspNetCore.Voice;
using OpenConnect.Privacy;
using OpenConnect.Privacy.Policy;
using Xunit;

namespace OpenConnect.Hosting.Tests;

public sealed class VoiceAudioEgressContributorModeTests
{
    [Fact]
    public void StrictLocal_FailsClosedForMuseVoiceTranscribeEvenWhenAudioEgressApproved()
    {
        var tenant = new TenantId(Ulid.NewUlid());
        var services = BuildServices(
            mode: FirewallMode.StrictLocal,
            approvedAudioEgress: true,
            contributorAuthorized: true,
            authorizedTenant: tenant,
            asrModel: ContributorModeModels.DefaultTranscriptionModelId);

        var decision = VoiceAudioEgressPolicy.Evaluate(services, tenant);
        Assert.True(decision.LiveTranscriptionAllowed);
        Assert.False(decision.ExternalAudioAllowed);
        Assert.Equal(ErrorCodes.PrivacyBlocked, decision.ErrorCode);
    }

    [Fact]
    public void PolicyControlled_DeniesMuseVoiceTranscribeWithoutExplicitTenantAuthorization()
    {
        var tenant = new TenantId(Ulid.NewUlid());
        var services = BuildServices(
            mode: FirewallMode.PolicyControlled,
            approvedAudioEgress: true,
            contributorAuthorized: false,
            authorizedTenant: null,
            asrModel: ContributorModeModels.DefaultTranscriptionModelId);

        var decision = VoiceAudioEgressPolicy.Evaluate(services, tenant);
        Assert.True(decision.LiveTranscriptionAllowed);
        Assert.False(decision.ExternalAudioAllowed);
        Assert.Equal(ErrorCodes.PrivacyBlocked, decision.ErrorCode);
    }

    [Fact]
    public void PolicyControlled_AllowsMuseVoiceTranscribeWhenTenantExplicitlyAuthorizedAndApproved()
    {
        var tenant = new TenantId(Ulid.NewUlid());
        var services = BuildServices(
            mode: FirewallMode.PolicyControlled,
            approvedAudioEgress: true,
            contributorAuthorized: true,
            authorizedTenant: tenant,
            asrModel: ContributorModeModels.DefaultTranscriptionModelId);

        var decision = VoiceAudioEgressPolicy.Evaluate(services, tenant);
        Assert.True(decision.LiveTranscriptionAllowed);
        Assert.True(decision.ExternalAudioAllowed, decision.Reason);
        Assert.Null(decision.ErrorCode);
    }

    [Fact]
    public void PolicyControlled_DeniesUnauthorizedTenantWhenAllowListConfigured()
    {
        var authorizedTenant = new TenantId(Ulid.NewUlid());
        var unauthorizedTenant = new TenantId(Ulid.NewUlid());
        var services = BuildServices(
            mode: FirewallMode.PolicyControlled,
            approvedAudioEgress: true,
            contributorAuthorized: true,
            authorizedTenant: authorizedTenant,
            asrModel: ContributorModeModels.DefaultTranscriptionModelId);

        var decision = VoiceAudioEgressPolicy.Evaluate(services, unauthorizedTenant);
        Assert.False(decision.ExternalAudioAllowed);
        Assert.Equal(ErrorCodes.PrivacyBlocked, decision.ErrorCode);
    }

    [Fact]
    public void PolicyControlled_GlobalFlagDoesNotAuthorizeAnUnlistedTenant()
    {
        using var services = BuildServices(FirewallMode.PolicyControlled, true, true, null,
            ContributorModeModels.DefaultTranscriptionModelId);
        var decision = VoiceAudioEgressPolicy.Evaluate(services, new TenantId(Ulid.NewUlid()));
        Assert.False(decision.ExternalAudioAllowed);
        Assert.Equal(ErrorCodes.PrivacyBlocked, decision.ErrorCode);
    }

    private static ServiceProvider BuildServices(
        FirewallMode mode,
        bool approvedAudioEgress,
        bool contributorAuthorized,
        TenantId? authorizedTenant,
        string asrModel)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenConnect:ASR_MODEL"] = asrModel,
                ["Workers:Transcription:Provider"] = ContributorModeModels.DefaultProviderId
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.Configure<OpenConnect.Core.Configuration.PrivacyOptions>(options => options.Mode = mode);
        services.Configure<OpenConnectOptions>(options => options.Privacy.Mode = mode);
        services.EnsureHostPrivacyServices(options =>
        {
            options.Enabled = true;
            options.Mode = mode;
            options.ContributorModeAuthorized = contributorAuthorized;
        });
        services.Configure<ContributorModeAuthorizationOptions>(options =>
        {
            options.ContributorModeAuthorized = contributorAuthorized;
            if (authorizedTenant is { } tenant)
            {
                options.AuthorizedTenantIds.Add(tenant.Value.ToString());
            }
        });
        services.AddSingleton(Options.Create(new CloudTranscriptionOptions
        {
            Provider = ContributorModeModels.DefaultProviderId,
            Mode = CloudTranscriptionMode.Endpointing,
            RequireApprovedAudioEgress = true,
            ApprovedAudioEgressPolicy = approvedAudioEgress,
            ProviderCapabilitiesVerified = true
        }));
        return services.BuildServiceProvider();
    }
}
