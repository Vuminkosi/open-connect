using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using OpenConnect.Docs.Cloud;
using OpenConnect.Docs.Services;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class FirewallDashboardAndReadinessTests
{
    [Fact]
    public void CloudReleaseConfigurationValidator_RejectsMissingOrOverlappingTrustBindings()
    {
        var incomplete = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CLOUD_AUTHORITY_ORIGIN"] = "https://documentation-site:8443",
                ["OpenConnect:Cloud:GatewayTrust:Enabled"] = "true",
                ["OpenConnect:Cloud:WorkerTrust:Enabled"] = "false",
                ["OpenConnect:Cloud:HostPrivacyTrust:Enabled"] = "true",
            })
            .Build();

        var errors = CloudReleaseConfigurationValidator.Validate(incomplete);
        Assert.NotEmpty(errors);
        Assert.Contains(errors, e => e.Contains("CloudControlPlane", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("WorkerTrust", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("Identity", StringComparison.Ordinal));

        var overlapping = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:CloudControlPlane"] = "Host=postgres;Database=openconnect_cloud;Username=oc;Password=strong_value",
                ["OpenConnect:Cloud:GatewayTrust:Enabled"] = "true",
                ["OpenConnect:Cloud:GatewayTrust:ClientCertificateSha256:0"] = new string('a', 64),
                ["OpenConnect:Cloud:WorkerTrust:Enabled"] = "true",
                ["OpenConnect:Cloud:WorkerTrust:Certificates:0:DeploymentId"] = Guid.NewGuid().ToString("D"),
                ["OpenConnect:Cloud:WorkerTrust:Certificates:0:ClientCertificateSha256"] = new string('b', 64),
                ["OpenConnect:Cloud:HostPrivacyTrust:Enabled"] = "true",
                ["OpenConnect:Cloud:HostPrivacyTrust:ClientCertificateSha256:0"] = new string('a', 64),
                ["OpenConnect:Cloud:Identity:Enabled"] = "true",
                ["OpenConnect:Cloud:Identity:Authority"] = "https://id.openconnect.internal",
                ["OpenConnect:Cloud:Identity:ClientId"] = "application",
                ["OpenConnect:Cloud:Identity:ClientSecret"] = "credential",
            })
            .Build();

        var overlapErrors = CloudReleaseConfigurationValidator.Validate(overlapping);
        Assert.Contains(overlapErrors, e => e.Contains("must not overlap", StringComparison.OrdinalIgnoreCase));

        var valid = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:CloudControlPlane"] = "Host=postgres;Database=openconnect_cloud;Username=oc;Password=strong_value",
                ["OpenConnect:Cloud:GatewayTrust:Enabled"] = "true",
                ["OpenConnect:Cloud:GatewayTrust:ClientCertificateSha256:0"] = new string('1', 64),
                ["OpenConnect:Cloud:WorkerTrust:Enabled"] = "true",
                ["OpenConnect:Cloud:WorkerTrust:Certificates:0:DeploymentId"] = Guid.NewGuid().ToString("D"),
                ["OpenConnect:Cloud:WorkerTrust:Certificates:0:ClientCertificateSha256"] = new string('2', 64),
                ["OpenConnect:Cloud:HostPrivacyTrust:Enabled"] = "true",
                ["OpenConnect:Cloud:HostPrivacyTrust:ClientCertificateSha256:0"] = new string('3', 64),
                ["OpenConnect:Cloud:Identity:Enabled"] = "true",
                ["OpenConnect:Cloud:Identity:Authority"] = "https://id.openconnect.internal",
                ["OpenConnect:Cloud:Identity:ClientId"] = "application",
                ["OpenConnect:Cloud:Identity:ClientSecret"] = "credential",
            })
            .Build();

        Assert.Empty(CloudReleaseConfigurationValidator.Validate(valid));
    }

    [Fact]
    public void ReleaseConfiguration_RejectsMalformedPinsOverlapsAndIdentityGaps()
    {
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:CloudControlPlane"] = "Host=database;Database=cloud",
            ["OpenConnect:Cloud:GatewayTrust:Enabled"] = "true",
            ["OpenConnect:Cloud:GatewayTrust:ClientCertificateSha256:0"] = new string('a', 64),
            ["OpenConnect:Cloud:WorkerTrust:Enabled"] = "true",
            ["OpenConnect:Cloud:WorkerTrust:Certificates:0:DeploymentId"] = Guid.NewGuid().ToString(),
            ["OpenConnect:Cloud:WorkerTrust:Certificates:0:ClientCertificateSha256"] = new string('A', 64),
            ["OpenConnect:Cloud:HostPrivacyTrust:Enabled"] = "true",
            ["OpenConnect:Cloud:HostPrivacyTrust:ClientCertificateSha256:0"] = new string('0', 64),
            ["OpenConnect:Cloud:Identity:Enabled"] = "true",
            ["OpenConnect:Cloud:Identity:Authority"] = "http://id.example",
        };
        var errors = CloudReleaseConfigurationValidator.Validate(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        Assert.Contains(errors, error => error.Contains("must not overlap", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("nonzero", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.StartsWith("identity:", StringComparison.Ordinal));
        values["OpenConnect:Cloud:WorkerTrust:Certificates:0:DeploymentId"] = "invalid-guid";
        values["OpenConnect:Cloud:GatewayTrust:ClientCertificateSha256:0"] = "not-a-pin";
        errors = CloudReleaseConfigurationValidator.Validate(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        Assert.Contains(errors, error => error.Contains("WorkerTrust", StringComparison.Ordinal));
        Assert.Contains(errors, error => error.Contains("GatewayTrust", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReleaseReadiness_DoesNotTreatConfiguredIdentityAsObservedReady()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenConnect:Cloud:Identity:Enabled"] = "true",
            ["OpenConnect:Cloud:Identity:Authority"] = "https://id.example",
            ["OpenConnect:Cloud:Identity:ClientId"] = "application",
            ["OpenConnect:Cloud:Identity:ClientSecret"] = "credential"
        }).Build();
        var service = new CloudReadinessService(new UnusedCloudContextFactory());
        var report = await service.GetReleaseReadinessAsync(configuration, false, CancellationToken.None);
        var identity = Assert.Single(report.Components, component => component.Component == "identityProvider");
        Assert.True(identity.Configured);
        Assert.False(identity.Ready);
        Assert.Equal("not_verified", identity.Status);
        Assert.False(report.Ready);
    }

    private sealed class UnusedCloudContextFactory : IDbContextFactory<CloudControlPlaneDbContext>
    {
        public CloudControlPlaneDbContext CreateDbContext() => throw new InvalidOperationException("Database must not be accessed.");
    }

    [Fact]
    public void CloudControlPlaneDbContext_ConfiguresPersistentSecurityEvidenceEntity()
    {
        var options = new DbContextOptionsBuilder<CloudControlPlaneDbContext>()
            .UseNpgsql("Host=localhost;Database=openconnect_model_check;Username=test;Password=test")
            .Options;
        using var db = new CloudControlPlaneDbContext(options);
        var entityType = db.Model.FindEntityType(typeof(CloudSecurityEvidenceEntity));
        Assert.NotNull(entityType);
    }

    [Fact]
    public void DocumentationAssistantAvailability_ReportsHonestStatus()
    {
        Assert.Equal("unavailable", new DocumentationAssistantAvailability(false).Status);
        Assert.Equal("configured", new DocumentationAssistantAvailability(true).Status);
    }
}
