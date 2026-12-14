using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using OpenConnect.Docs.Cloud;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class CloudLocalIdentityConfigurationTests
{
    private const string StrongPassword = "Correct-Horse-Battery-Staple-9!";
    private const string Issuer = "local:app.example.com";

    [Theory]
    [InlineData("shortpass01", CloudLocalIdentityCodes.PasswordTooShort)]
    [InlineData("password1234", CloudLocalIdentityCodes.PasswordIsCommon)]
    [InlineData("admin@example.com", CloudLocalIdentityCodes.PasswordMatchesIdentity)]
    public void WeakInlinePasswordReturnsThePolicyCode(string password, string expectedCode)
    {
        var configuration = Build(new Dictionary<string, string?>
        {
            ["OpenConnect:Cloud:Identity:Local:BootstrapPassword"] = password,
        });

        var errors = CloudLocalIdentityConfiguration.Validate(configuration);

        Assert.Contains(expectedCode, errors);
        var exception = Assert.Throws<CloudLocalIdentityConfigurationException>(
            () => CloudLocalIdentityConfiguration.Load(configuration));
        Assert.Equal(expectedCode, exception.Code);
    }

    [Fact]
    public async Task PasswordFileSourceIsReportedNotVerifiedByValidateAndReadinessButLoadsSuccessfully()
    {
        var path = Path.Combine(Path.GetTempPath(), "openconnect-local-" + Guid.NewGuid().ToString("N") + ".secret");
        File.WriteAllText(path, StrongPassword);
        try
        {
            var configuration = Build(new Dictionary<string, string?>
            {
                ["OpenConnect:Cloud:Identity:Local:BootstrapPassword"] = null,
                ["OpenConnect:Cloud:Identity:Local:BootstrapPasswordFile"] = path,
            });

            var errors = CloudLocalIdentityConfiguration.Validate(configuration);
            Assert.Equal(new[] { CloudLocalIdentityCodes.BootstrapPasswordNotVerified }, errors);

            // Readiness must report not_verified rather than ready, because the file content was not read.
            var readiness = new CloudReadinessService(new UnusedDbContextFactory());
            var report = await readiness.GetReleaseReadinessAsync(configuration, databaseConfigured: false, CancellationToken.None);
            var component = Assert.Single(report.Components, c => c.Component == "localIdentity");
            Assert.True(component.Configured);
            Assert.False(component.Ready);
            Assert.Equal("not_verified", component.Status);

            // Release validation may warn, but a file-sourced password is not a hard error.
            var releaseConfiguration = Build(new Dictionary<string, string?>
            {
                ["OpenConnect:Cloud:Identity:Local:BootstrapPassword"] = null,
                ["OpenConnect:Cloud:Identity:Local:BootstrapPasswordFile"] = path,
                ["CLOUD_AUTHORITY_ORIGIN"] = "https://cloud.example",
            });
            var releaseErrors = CloudReleaseConfigurationValidator.Validate(releaseConfiguration);
            Assert.DoesNotContain(releaseErrors,
                error => error.Contains(CloudLocalIdentityCodes.BootstrapPasswordNotVerified, StringComparison.Ordinal));

            // The startup loader reads the file, enforces the policy, and accepts the credential.
            var options = CloudLocalIdentityConfiguration.Load(configuration);
            Assert.True(options.Enabled);
            Assert.Equal(StrongPassword, options.BootstrapPassword);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("Enabled")]
    [InlineData("BootstrapEnabled")]
    [InlineData("SyncCredentials")]
    public void MalformedBooleansThrowStableConfigurationCode(string key)
    {
        var configuration = Build(new Dictionary<string, string?>
        {
            ["OpenConnect:Cloud:Identity:Local:" + key] = "not-a-boolean",
        });

        var exception = Assert.Throws<CloudLocalIdentityConfigurationException>(
            () => CloudLocalIdentityConfiguration.Load(configuration));
        Assert.Equal(CloudLocalIdentityCodes.ConfigurationInvalid, exception.Code);
        Assert.NotEqual("not-a-boolean", exception.Message);
    }

    [Fact]
    public void MalformedEnabledIsReportedByValidateAsAStableCode()
    {
        var configuration = Build(new Dictionary<string, string?>
        {
            ["OpenConnect:Cloud:Identity:Local:Enabled"] = "yes",
        });

        var errors = CloudLocalIdentityConfiguration.Validate(configuration);

        Assert.Equal(new[] { CloudLocalIdentityCodes.ConfigurationInvalid }, errors);
    }

    [Theory]
    [InlineData("not-a-number")]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("43201")]
    public void InvalidSessionMinutesReturnStableCode(string value)
    {
        var configuration = Build(new Dictionary<string, string?>
        {
            ["OpenConnect:Cloud:Identity:Local:SessionMinutes"] = value,
        });

        Assert.Contains(CloudLocalIdentityCodes.SessionInvalid,
            CloudLocalIdentityConfiguration.Validate(configuration));
        var exception = Assert.Throws<CloudLocalIdentityConfigurationException>(
            () => CloudLocalIdentityConfiguration.Load(configuration));
        Assert.Equal(CloudLocalIdentityCodes.SessionInvalid, exception.Code);
    }

    [Fact]
    public void BlankSessionMinutesFallsBackToTheDefaultWithoutABinderException()
    {
        var configuration = Build(new Dictionary<string, string?>
        {
            ["OpenConnect:Cloud:Identity:Local:SessionMinutes"] = "   ",
        });

        Assert.DoesNotContain(CloudLocalIdentityCodes.SessionInvalid,
            CloudLocalIdentityConfiguration.Validate(configuration));
        var options = CloudLocalIdentityConfiguration.Load(configuration);
        Assert.Equal(CloudLocalIdentityConfiguration.DefaultSessionMinutes, options.SessionMinutes);
    }

    private static IConfiguration Build(Dictionary<string, string?> overrides)
    {
        var values = new Dictionary<string, string?>
        {
            ["OpenConnect:Cloud:Identity:Local:Enabled"] = "true",
            ["OpenConnect:Cloud:Identity:Local:Issuer"] = Issuer,
            ["OpenConnect:Cloud:Identity:Local:BootstrapEmail"] = "admin@example.com",
            ["OpenConnect:Cloud:Identity:Local:BootstrapOrganizationName"] = "Example Org",
            ["OpenConnect:Cloud:Identity:Local:BootstrapPassword"] = StrongPassword,
        };
        foreach (var pair in overrides)
            values[pair.Key] = pair.Value;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private sealed class UnusedDbContextFactory : IDbContextFactory<CloudControlPlaneDbContext>
    {
        public CloudControlPlaneDbContext CreateDbContext() => throw new NotSupportedException();
    }
}
