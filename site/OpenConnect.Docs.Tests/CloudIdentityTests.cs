using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using OpenConnect.Docs.Cloud;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class CloudIdentityTests
{
    [Fact]
    public void GoogleStepUpRequiresSameSubjectRecentTimeAndMfa()
    {
        var now = DateTimeOffset.UtcNow;
        ClaimsPrincipal Principal(string subject, DateTimeOffset at, string method) => new(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, subject),
            new Claim("auth_time", at.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new Claim("amr", method),
            new Claim(CloudIdentity.IssuerClaim, CloudIdentity.GoogleIssuer, ClaimValueTypes.String, "OpenConnect.Cloud")
        ], "oidc"));
        var valid = Principal("subject", now, "mfa");
        Assert.True(CloudGoogleStepUp.Valid(valid, "subject", now));
        Assert.False(CloudGoogleStepUp.Valid(valid, "another-subject", now));
        Assert.False(CloudGoogleStepUp.Valid(Principal("subject", now.AddMinutes(-6), "mfa"), "subject", now));
        Assert.False(CloudGoogleStepUp.Valid(Principal("subject", now.AddMinutes(1), "mfa"), "subject", now));
        Assert.False(CloudGoogleStepUp.Valid(Principal("subject", now, "pwd"), "subject", now));
        Assert.False(CloudGoogleStepUp.Valid(new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "subject")], "oidc")), "subject", now));
        Assert.NotNull(CloudGoogleStepUp.Create(valid, "/cloud/organizations"));
        Assert.Null(CloudGoogleStepUp.Create(new ClaimsPrincipal(new ClaimsIdentity()), "/cloud"));
    }

    [Fact]
    public void ProviderSuppliedIssuerMarkerCannotResolveAnUntrustedSubject()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, "same-subject"),
            new Claim(CloudIdentity.IssuerClaim, CloudIdentity.GoogleIssuer, ClaimValueTypes.String, "https://issuer.example")
        ], "test"));

        // Fail closed: a marker not stamped by the trusted handler is not a recognised issuer,
        // and the configured OIDC authority is no longer used as a fallback.
        Assert.Null(CloudSubjectResolver.FromPrincipal(principal, "https://issuer.example"));
        Assert.False(CloudIdentity.IsGoogle(principal));
    }

    [Fact]
    public void LocallyStampedGoogleIssuerSeparatesMatchingSubjects()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, "same-subject"),
            new Claim(CloudIdentity.IssuerClaim, CloudIdentity.GoogleIssuer, ClaimValueTypes.String, "OpenConnect.Cloud")
        ], "test"));

        Assert.Equal(new CloudSubject(CloudIdentity.GoogleIssuer, "same-subject"),
            CloudSubjectResolver.FromPrincipal(principal, "https://issuer.example"));
        Assert.True(CloudIdentity.IsGoogle(principal));
    }
    [Fact]
    public async Task GoogleConfigurationUsesCodePkceAndStampsOnlyTheValidatedIdentity()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        var sectionConfig = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Identity:Google:Enabled"] = "true",
            ["Identity:Google:ClientId"] = "client",
            ["Identity:Google:ClientSecret"] = "secret"
        }).Build();
        services.AddCloudIdentityProviders(sectionConfig.GetSection("Identity"));
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(CloudIdentity.GoogleScheme);
        Assert.Equal(CloudIdentity.GoogleIssuer, options.Authority);
        Assert.Equal("code", options.ResponseType);
        Assert.Equal("query", options.ResponseMode);
        Assert.True(options.UsePkce);
        Assert.False(options.SaveTokens);
        Assert.Equal("/cloud/signin-google", options.CallbackPath.Value);
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, "user"),
            new Claim(CloudIdentity.IssuerClaim, "https://attacker.example"),
            new Claim("openconnect:cloud:strong-auth-time", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(), ClaimValueTypes.Integer64, "OpenConnect.Cloud")
        ], "oidc"));
        var context = new TokenValidatedContext(new DefaultHttpContext(),
            new AuthenticationScheme(CloudIdentity.GoogleScheme, null, typeof(OpenIdConnectHandler)),
            options, principal, new AuthenticationProperties());

        await options.Events.OnTokenValidated(context);

        Assert.Equal(new CloudSubject(CloudIdentity.GoogleIssuer, "user"), CloudSubjectResolver.FromPrincipal(principal, "https://other.example"));
        Assert.Single(principal.FindAll(CloudIdentity.IssuerClaim));

        var stepUpProperties = new AuthenticationProperties();
        stepUpProperties.Items[CloudGoogleStepUp.SubjectKey] = "user";
        var missingEvidence = new TokenValidatedContext(new DefaultHttpContext(),
            new AuthenticationScheme(CloudIdentity.GoogleScheme, null, typeof(OpenIdConnectHandler)), options,
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "user")], "oidc")), stepUpProperties);
        await options.Events.OnTokenValidated(missingEvidence);
        Assert.NotNull(missingEvidence.Result?.Failure);
        var withEvidence = new TokenValidatedContext(new DefaultHttpContext(),
            new AuthenticationScheme(CloudIdentity.GoogleScheme, null, typeof(OpenIdConnectHandler)), options,
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "user"),
                new Claim("auth_time", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString()), new Claim("amr", "mfa")], "oidc")), stepUpProperties);
        await options.Events.OnTokenValidated(withEvidence);
        Assert.Null(withEvidence.Result?.Failure);
        Assert.True(CloudIdentity.IsGoogle(withEvidence.Principal!));
        Assert.NotNull(CloudGoogleStepUp.GetEvidence(withEvidence.Principal!, DateTimeOffset.UtcNow));
        Assert.Null(CloudGoogleStepUp.GetEvidence(withEvidence.Principal!, DateTimeOffset.UtcNow.AddMinutes(6)));
        Assert.Null(CloudGoogleStepUp.GetEvidence(principal, DateTimeOffset.UtcNow));
        var redirect = new RedirectContext(new DefaultHttpContext(),
            new AuthenticationScheme(CloudIdentity.GoogleScheme, null, typeof(OpenIdConnectHandler)), options, stepUpProperties)
        { ProtocolMessage = new OpenIdConnectMessage() };
        await options.Events.OnRedirectToIdentityProvider(redirect);
        Assert.Equal("login", redirect.ProtocolMessage.Prompt);
        Assert.Equal("0", redirect.ProtocolMessage.GetParameter("max_age"));
        Assert.Contains("auth_time", redirect.ProtocolMessage.GetParameter("claims"));
        Assert.Contains("amr", redirect.ProtocolMessage.GetParameter("claims"));
    }

    [Fact]
    public void EnablingGoogleWithoutCredentialsFailsStartup()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Identity:Google:Enabled"] = "true"
        }).Build();
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddCloudIdentityProviders(config.GetSection("Identity")));
    }
    [Theory]
    [InlineData("/cloud/organizations", "/cloud/organizations")]
    [InlineData("//evil.example", "/cloud")]
    [InlineData("/cloud/\\evil.example", "/cloud")]
    [InlineData("https://evil.example/cloud", "/cloud")]
    [InlineData("/cloudy", "/cloud")]
    public void ReturnDestinationCannotLeaveCloud(string supplied, string expected) =>
        Assert.Equal(expected, CloudIdentityEndpoints.CloudReturnUrl(supplied));
    [Fact]
    public void DisablingProviderRejectsExistingSessions()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Identity:Enabled"] = "true",
            ["Identity:Authority"] = "https://issuer.example",
            ["Identity:Google:Enabled"] = "false"
        }).Build().GetSection("Identity");
        var google = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, "user"),
            new Claim(CloudIdentity.IssuerClaim, CloudIdentity.GoogleIssuer, ClaimValueTypes.String, "OpenConnect.Cloud")
        ], "test"));
        var legacy = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, "user", ClaimValueTypes.String, "https://issuer.example")
        ], "test"));

        Assert.False(CloudIdentity.IsEnabled(google, configuration));
        Assert.True(CloudIdentity.IsEnabled(legacy, configuration));
        configuration["Authority"] = "https://other.example";
        Assert.False(CloudIdentity.IsEnabled(legacy, configuration));
        configuration["Enabled"] = "false";
        Assert.False(CloudIdentity.IsEnabled(legacy, configuration));
    }
}
