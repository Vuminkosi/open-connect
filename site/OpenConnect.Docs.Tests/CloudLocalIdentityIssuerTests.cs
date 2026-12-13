using Microsoft.Extensions.Configuration;
using OpenConnect.Docs.Cloud;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class CloudLocalIdentityIssuerTests
{
    [Theory]
    [InlineData("Example.COM", "local:example.com")]
    [InlineData("  App.Example.COM  ", "local:app.example.com")]
    [InlineData("LOCALHOST", "local:localhost")]
    public void ResolveDerivesLowercasedIssuerFromPublicHost(string publicHost, string expected) =>
        Assert.Equal(expected, CloudLocalIdentityIssuer.Resolve(null, publicHost));

    [Fact]
    public void ResolvePrefersAConfiguredIssuerOverThePublicHost() =>
        Assert.Equal("local:configured",
            CloudLocalIdentityIssuer.Resolve("  local:configured  ", "public.example.com"));

    [Fact]
    public void ResolveReturnsNullWhenNeitherSourceIsProvided()
    {
        Assert.Null(CloudLocalIdentityIssuer.Resolve(null, null));
        Assert.Null(CloudLocalIdentityIssuer.Resolve("   ", "  "));
    }

    [Theory]
    [InlineData("local:app.example.com", true)]
    [InlineData("local:a", true)]
    [InlineData("local:0", true)]
    public void ValidIssuersAreAccepted(string issuer, bool expected) =>
        Assert.Equal(expected, CloudLocalIdentityIssuer.IsValid(issuer));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://app.example.com")]
    [InlineData("urn:openconnect:bootstrap")]
    [InlineData("local:App.Example.com")]
    [InlineData("local:app example")]
    [InlineData(" local:app.example.com")]
    [InlineData("app.example.com")]
    [InlineData("local:-leading")]
    [InlineData("local:.leading")]
    public void InvalidIssuersAreRejected(string? issuer) =>
        Assert.False(CloudLocalIdentityIssuer.IsValid(issuer));

    [Fact]
    public void IdentifierLongerThan254CharactersIsRejected()
    {
        var atLimit = "local:" + new string('a', CloudLocalIdentityIssuer.MaximumIdentifierLength);
        var tooLong = "local:" + new string('a', CloudLocalIdentityIssuer.MaximumIdentifierLength + 1);

        Assert.True(CloudLocalIdentityIssuer.IsValid(atLimit));
        Assert.False(CloudLocalIdentityIssuer.IsValid(tooLong));
    }

    [Fact]
    public void ReservedIssuersCollideWithConfiguredAuthorityGoogleAndBootstrap()
    {
        Assert.True(CloudLocalIdentityIssuer.IsReserved("https://id.example", "https://id.example"));
        Assert.True(CloudLocalIdentityIssuer.IsReserved(CloudIdentity.GoogleIssuer, "https://id.example"));
        Assert.True(CloudLocalIdentityIssuer.IsReserved(CloudLocalIdentityIssuer.BootstrapIssuer, "https://id.example"));
        Assert.False(CloudLocalIdentityIssuer.IsReserved("local:app.example.com", "https://id.example"));
        Assert.False(CloudLocalIdentityIssuer.IsReserved("local:app.example.com", null));
    }

    [Fact]
    public void ConfigurationLoadFailsClosedWhenTheLocalIssuerCollidesWithTheOidcAuthority()
    {
        var configuration = BuildConfiguration(new Dictionary<string, string?>
        {
            ["OpenConnect:Cloud:Identity:Local:Enabled"] = "true",
            ["OpenConnect:Cloud:Identity:Local:Issuer"] = "local:app.example.com",
            ["OpenConnect:Cloud:Identity:Authority"] = "local:app.example.com",
            ["OpenConnect:Cloud:Identity:Local:BootstrapEmail"] = "admin@example.com",
            ["OpenConnect:Cloud:Identity:Local:BootstrapOrganizationName"] = "Example Org",
            ["OpenConnect:Cloud:Identity:Local:BootstrapPassword"] = "A-strong-local-passphrase!",
        });

        var exception = Assert.Throws<CloudLocalIdentityConfigurationException>(
            () => CloudLocalIdentityConfiguration.Load(configuration));
        Assert.Equal(CloudLocalIdentityCodes.IssuerConflict, exception.Code);
    }

    private static IConfiguration BuildConfiguration(Dictionary<string, string?> values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values).Build();
}
