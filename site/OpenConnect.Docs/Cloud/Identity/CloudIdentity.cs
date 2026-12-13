using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Configuration;

namespace OpenConnect.Docs.Cloud;

public static class CloudIdentity
{
    public const string GoogleScheme = "CloudGoogle";
    public const string GoogleIssuer = "https://accounts.google.com";
    public const string IssuerClaim = "openconnect:cloud:issuer";
    private const string LocalClaimIssuer = "OpenConnect.Cloud";

    public static Task StampIssuerAsync(TokenValidatedContext context, string issuer)
    {
        if (context.Principal?.Identity is not ClaimsIdentity identity)
        {
            context.Fail("Missing authenticated identity.");
            return Task.CompletedTask;
        }
        foreach (var claimsIdentity in context.Principal.Identities)
            foreach (var claim in claimsIdentity.FindAll(IssuerClaim).ToArray())
                claimsIdentity.RemoveClaim(claim);
        identity.AddClaim(new Claim(IssuerClaim, issuer, ClaimValueTypes.String, LocalClaimIssuer));
        return Task.CompletedTask;
    }

    public static Task HandleRemoteFailureAsync(RemoteFailureContext context)
    {
        context.HandleResponse();
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Redirect("/cloud/sign-in?error=authentication_failed");
        return Task.CompletedTask;
    }

    public static string? GetIssuer(ClaimsPrincipal principal) =>
        principal.Claims.FirstOrDefault(claim => claim.Type == IssuerClaim && claim.Issuer == LocalClaimIssuer)?.Value;

    public static bool IsEnabled(ClaimsPrincipal? principal, IConfigurationSection identity)
    {
        if (principal?.Identity?.IsAuthenticated != true)
            return false;
        var issuer = GetIssuer(principal);
        if (issuer is null)
        {
            var subject = principal.FindFirst(ClaimTypes.NameIdentifier) ?? principal.FindFirst("sub");
            return identity.GetValue<bool>("Enabled") && subject is not null &&
                string.Equals(subject.Issuer, identity["Authority"], StringComparison.Ordinal);
        }
        var local = identity.GetSection("Local");
        return (identity.GetValue<bool>("Enabled") && string.Equals(issuer, identity["Authority"], StringComparison.Ordinal)) ||
            (identity.GetValue<bool>("Google:Enabled") && string.Equals(issuer, GoogleIssuer, StringComparison.Ordinal)) ||
            (local.GetValue<bool>("Enabled") && !string.IsNullOrEmpty(local["Issuer"]) &&
                string.Equals(issuer, local["Issuer"], StringComparison.Ordinal));
    }

    public static bool IsGoogle(ClaimsPrincipal principal) =>
        string.Equals(GetIssuer(principal), GoogleIssuer, StringComparison.Ordinal);

    public static bool IsLocal(ClaimsPrincipal principal, IConfigurationSection identity) =>
        IsLocalIssuer(GetIssuer(principal), identity);

    public static bool IsLocalIssuer(string? issuer, IConfigurationSection identity)
    {
        if (string.IsNullOrEmpty(issuer))
            return false;
        var local = identity.GetSection("Local");
        return local.GetValue<bool>("Enabled") && !string.IsNullOrEmpty(local["Issuer"]) &&
            string.Equals(issuer, local["Issuer"], StringComparison.Ordinal);
    }

    /// <summary>
    /// Chooses authenticated schemes to sign out. Local (and Google) principals only sign the
    /// cookie out; only an external OIDC principal is also sent through its provider sign-out.
    /// Extracted for unit testing without a database.
    /// </summary>
    public static IReadOnlyList<string> SelectSignOutSchemes(ClaimsPrincipal principal, bool oidcEnabled,
        IConfigurationSection identity)
    {
        if (oidcEnabled && !IsGoogle(principal) && !IsLocal(principal, identity))
            return [CookieAuthenticationDefaults.AuthenticationScheme, OpenIdConnectDefaults.AuthenticationScheme];
        return [CookieAuthenticationDefaults.AuthenticationScheme];
    }
}
