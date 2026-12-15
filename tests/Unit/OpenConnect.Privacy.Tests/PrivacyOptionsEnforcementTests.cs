using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.Privacy.Policy;
using OpenConnect.Privacy.Rules;
using OpenConnect.Privacy.Tokenization;
using Xunit;

namespace OpenConnect.Privacy.Tests;

public sealed class PrivacyOptionsEnforcementTests
{
    private const string SyntheticSecret = "sk-testtoken1234567890abcdef";

    private static EgressContext CreateContext(EgressDestination destination) =>
        new(new TenantId(Ulid.NewUlid()), new PrincipalId(Ulid.NewUlid()), new SessionId(Ulid.NewUlid()), destination);

    [Fact]
    public async Task RequireEgressValidation_ControlsOutboundEgressInspection()
    {
        var detector = new RulesSecurityDetector();
        var engine = new PolicyEngine(detector);

        var enabledFirewall = new PrivacyFirewall(
            Options.Create(new PrivacyOptions { RequireEgressValidation = true }),
            engine);
        var disabledFirewall = new PrivacyFirewall(
            Options.Create(new PrivacyOptions { RequireEgressValidation = false }),
            engine);

        var input = $"Use secret {SyntheticSecret} for test.";
        var context = CreateContext(EgressDestination.ExternalModel);

        var enforced = await enabledFirewall.EvaluateAsync(input, context);
        Assert.True(enforced.Allowed);
        Assert.Equal(SecurityPolicyAction.Mask, enforced.Action);
        Assert.DoesNotContain(SyntheticSecret, enforced.SanitizedContent!, StringComparison.Ordinal);

        var bypassed = await disabledFirewall.EvaluateAsync(input, context);
        Assert.True(bypassed.Allowed);
        Assert.Equal(SecurityPolicyAction.Allow, bypassed.Action);
        Assert.Equal("egress_validation_disabled", bypassed.Reason);
        Assert.Equal(input, bypassed.SanitizedContent);

        // LocalOnly still forbids external egress even when RequireEgressValidation is false.
        var localOnly = new PrivacyFirewall(
            Options.Create(new PrivacyOptions { Mode = FirewallMode.LocalOnly, RequireEgressValidation = false }),
            engine);
        var localOnlyDecision = await localOnly.EvaluateAsync(input, context);
        Assert.False(localOnlyDecision.Allowed);
        Assert.Equal("remote_egress_forbidden", localOnlyDecision.Reason);
    }

    [Fact]
    public async Task EnableOutputInspection_ControlsOutputDestinationInspection()
    {
        var detector = new RulesSecurityDetector();
        var engine = new PolicyEngine(detector);

        var enabledFirewall = new PrivacyFirewall(
            Options.Create(new PrivacyOptions { EnableOutputInspection = true }),
            engine);
        var disabledFirewall = new PrivacyFirewall(
            Options.Create(new PrivacyOptions { EnableOutputInspection = false }),
            engine);

        var output = $"Response leaked {SyntheticSecret}.";
        var outputContext = CreateContext(EgressDestination.Output);

        var enforced = await enabledFirewall.EvaluateAsync(output, outputContext);
        Assert.True(enforced.Allowed);
        Assert.Equal(SecurityPolicyAction.Mask, enforced.Action);
        Assert.DoesNotContain(SyntheticSecret, enforced.SanitizedContent!, StringComparison.Ordinal);

        var bypassed = await disabledFirewall.EvaluateAsync(output, outputContext);
        Assert.True(bypassed.Allowed);
        Assert.Equal(SecurityPolicyAction.Allow, bypassed.Action);
        Assert.Equal("output_inspection_disabled", bypassed.Reason);
        Assert.Equal(output, bypassed.SanitizedContent);

        // Disabling output inspection does NOT disable outbound ExternalModel egress validation.
        var outboundContext = CreateContext(EgressDestination.ExternalModel);
        var outbound = await disabledFirewall.EvaluateAsync(output, outboundContext);
        Assert.True(outbound.Allowed);
        Assert.Equal(SecurityPolicyAction.Mask, outbound.Action);
        Assert.DoesNotContain(SyntheticSecret, outbound.SanitizedContent!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EnableTokenization_ControlsVaultStorageVsStaticRedaction()
    {
        var context = CreateContext(EgressDestination.ExternalModel);
        const string input = "Contact alice@example.com for details.";

        var tokenizedServices = new ServiceCollection();
        tokenizedServices.EnsureHostPrivacyServices(o => o.EnableTokenization = true);
        tokenizedServices.AddOpenConnectRulesDetector();
        using (var provider = tokenizedServices.BuildServiceProvider())
        {
            var firewall = provider.GetRequiredService<IPrivacyFirewall>();
            var vault = Assert.IsType<TokenVault>(provider.GetRequiredService<ITokenVault>());
            var decision = await firewall.EvaluateAsync(input, context);
            Assert.True(decision.Allowed);
            Assert.DoesNotContain("alice@example.com", decision.SanitizedContent!, StringComparison.Ordinal);
            Assert.DoesNotContain("[OC_EMAIL]", decision.SanitizedContent!, StringComparison.Ordinal);
            Assert.Equal(1, vault.Count);
        }

        var redactedServices = new ServiceCollection();
        redactedServices.EnsureHostPrivacyServices(o => o.EnableTokenization = false);
        redactedServices.AddOpenConnectRulesDetector();
        using (var provider = redactedServices.BuildServiceProvider())
        {
            var firewall = provider.GetRequiredService<IPrivacyFirewall>();
            var vault = Assert.IsType<TokenVault>(provider.GetRequiredService<ITokenVault>());
            var decision = await firewall.EvaluateAsync(input, context);
            Assert.True(decision.Allowed);
            Assert.DoesNotContain("alice@example.com", decision.SanitizedContent!, StringComparison.Ordinal);
            Assert.Contains("[OC_EMAIL]", decision.SanitizedContent!, StringComparison.Ordinal);
            Assert.Equal(0, vault.Count);
        }
    }

    [Fact]
    public void EveryPublicPrivacyOptionHasAReaderInPrivacySource()
    {
        var repoRoot = FindRepoRoot();
        var privacySourceDir = Path.Combine(repoRoot, "src", "OpenConnect.Privacy");
        Assert.True(Directory.Exists(privacySourceDir), $"Expected source directory at {privacySourceDir}");

        var sourceContents = Directory.EnumerateFiles(privacySourceDir, "*.cs", SearchOption.AllDirectories)
            .Where(path => !string.Equals(Path.GetFileName(path), "PrivacyContracts.cs", StringComparison.Ordinal))
            .Select(File.ReadAllText)
            .ToArray();

        var properties = typeof(PrivacyOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance);
        Assert.NotEmpty(properties);

        // Documented legacy compatibility flag that intentionally never authorizes tenants on its own.
        var documentedLegacyNoOpProperties = new HashSet<string>(StringComparer.Ordinal)
        {
            nameof(PrivacyOptions.ContributorModeAuthorized)
        };

        foreach (var property in properties)
        {
            if (documentedLegacyNoOpProperties.Contains(property.Name))
                continue;
            var token = "." + property.Name;
            var hasReader = sourceContents.Any(content => content.Contains(token, StringComparison.Ordinal));
            Assert.True(hasReader, $"Public PrivacyOptions.{property.Name} has no reader in src/OpenConnect.Privacy.");
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "OpenConnect.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate repository root containing OpenConnect.slnx.");
    }
}
