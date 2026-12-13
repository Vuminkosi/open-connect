using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenConnect.Docs.Cloud;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class CloudLocalSessionTests
{
    private const string Issuer = "local:app.example.com";

    [Fact]
    public void IdentityUsesTheAccountIdAsSubjectAndCarriesTheIssuerAndSecurityStamp()
    {
        var account = new CloudLocalAccountAuthSnapshot(Guid.NewGuid(), "user@example.com", "User@Example.com",
            "hash", "stamp-value", 0, null);

        var identity = CloudLocalSession.CreateIdentity(account, Issuer);
        var principal = new ClaimsPrincipal(identity);

        Assert.Equal("OpenConnect.Cloud.Local", identity.AuthenticationType);
        Assert.Equal(CloudLocalEmail.ToSubjectId(account.Id), identity.FindFirst(ClaimTypes.NameIdentifier)?.Value);
        Assert.Equal("User@Example.com", identity.FindFirst(ClaimTypes.Name)?.Value);
        Assert.Equal(Issuer, identity.FindFirst(CloudIdentity.IssuerClaim)?.Value);
        Assert.Equal("stamp-value", identity.FindFirst(CloudLocalSession.SecurityStampClaim)?.Value);
        Assert.Equal(CloudLocalEmail.ToSubjectId(account.Id), CloudLocalSession.GetSubject(principal));
        Assert.Equal("stamp-value", CloudLocalSession.GetSecurityStamp(principal));
    }

    [Fact]
    public void ADuplicatedOrUntrustedSecurityStampIsNotAccepted()
    {
        var principal = new ClaimsPrincipal(CloudLocalSession.CreateIdentity(
            new CloudLocalAccountAuthSnapshot(Guid.NewGuid(), "user@example.com", "User", "hash", "stamp", 0, null), Issuer));

        ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim(CloudLocalSession.SecurityStampClaim,
            "second", ClaimValueTypes.String, CloudLocalSession.ClaimIssuer));
        Assert.Null(CloudLocalSession.GetSecurityStamp(principal));

        var untrusted = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString("N")),
            new Claim(CloudLocalSession.SecurityStampClaim, "stamp", ClaimValueTypes.String, "Untrusted"),
        ], "OpenConnect.Cloud.Local"));
        Assert.Null(CloudLocalSession.GetSecurityStamp(untrusted));
    }

    [Fact]
    public void SessionPropertiesAreBoundedAndNotPersistent()
    {
        var now = new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero);

        var properties = CloudLocalSession.CreateProperties(now, 480);

        Assert.False(properties.IsPersistent);
        Assert.False(properties.AllowRefresh);
        Assert.Equal(now.AddMinutes(480), properties.ExpiresUtc);
    }

    [Fact]
    public void LocalPrincipalSignsOutTheCookieOnly()
    {
        var identity = CloudLocalSession.CreateIdentity(
            new CloudLocalAccountAuthSnapshot(Guid.NewGuid(), "user@example.com", "User", "hash", "stamp", 0, null), Issuer);

        var schemes = CloudIdentity.SelectSignOutSchemes(new ClaimsPrincipal(identity), oidcEnabled: true,
            IdentityConfiguration());

        Assert.Equal(new[] { CookieAuthenticationDefaults.AuthenticationScheme }, schemes);
    }

    [Fact]
    public void GooglePrincipalSignsOutTheCookieOnly()
    {
        var principal = Principal(CloudIdentity.IssuerClaim, CloudIdentity.GoogleIssuer);

        var schemes = CloudIdentity.SelectSignOutSchemes(principal, oidcEnabled: true, IdentityConfiguration());

        Assert.Equal(new[] { CookieAuthenticationDefaults.AuthenticationScheme }, schemes);
    }

    [Fact]
    public void OidcPrincipalAlsoSignsOutTheProvider()
    {
        var principal = Principal(CloudIdentity.IssuerClaim, "https://id.example");

        var schemes = CloudIdentity.SelectSignOutSchemes(principal, oidcEnabled: true, IdentityConfiguration());

        Assert.Equal(new[] { CookieAuthenticationDefaults.AuthenticationScheme, OpenIdConnectDefaults.AuthenticationScheme }, schemes);
    }

    [Fact]
    public void OidcPrincipalUsesTheCookieOnlyWhenTheProviderIsDisabled()
    {
        var principal = Principal(CloudIdentity.IssuerClaim, "https://id.example");

        var schemes = CloudIdentity.SelectSignOutSchemes(principal, oidcEnabled: false, IdentityConfiguration());

        Assert.Equal(new[] { CookieAuthenticationDefaults.AuthenticationScheme }, schemes);
    }

    [Fact]
    public async Task DisabledLocalIdentityRegistersNoServicesAndNoRoute()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>()).Build();

        var options = services.AddCloudLocalIdentity(configuration);

        Assert.False(options.Enabled);
        using (var provider = services.BuildServiceProvider())
        {
            Assert.Null(provider.GetService<ICloudLocalPasswordHasher>());
            Assert.Null(provider.GetService<ICloudLocalAccountStore>());
            Assert.Null(provider.GetService<CloudLocalAuthenticator>());
            Assert.Null(provider.GetService<CloudLocalSessionValidator>());
        }

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        var app = builder.Build();
        try
        {
            app.MapCloudLocalSignInEndpoints(CloudLocalIdentityOptions.Disabled, oidcEnabled: false, googleEnabled: false);
            Assert.Empty(((IEndpointRouteBuilder)app).DataSources);

            // Control: proves the assertion above would observe a mapped endpoint.
            app.MapGet("/probe", () => "ok");
            Assert.NotEmpty(((IEndpointRouteBuilder)app).DataSources);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    private static ClaimsPrincipal Principal(string type, string value) =>
        new(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, "user"),
            new Claim(type, value, ClaimValueTypes.String, CloudLocalSession.ClaimIssuer),
        ], "oidc"));

    private static IConfigurationSection IdentityConfiguration() =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Identity:Enabled"] = "true",
            ["Identity:Authority"] = "https://id.example",
            ["Identity:Local:Enabled"] = "true",
            ["Identity:Local:Issuer"] = Issuer,
        }).Build().GetSection("Identity");
}
