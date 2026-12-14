using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;

namespace OpenConnect.Docs.Cloud;

internal static class CloudGoogleStepUp
{
    internal const string SubjectKey = "openconnect:step-up:subject";
    private const string EvidenceClaim = "openconnect:cloud:strong-auth-time";
    private const string LocalIssuer = "OpenConnect.Cloud";
    private const string AuthenticationMethods = "http://schemas.microsoft.com/claims/authnmethodsreferences";
    private static readonly TimeSpan MaximumAge = TimeSpan.FromMinutes(5);

    internal static AuthenticationProperties? Create(ClaimsPrincipal principal, string? returnUrl)
    {
        if (principal.Identity?.IsAuthenticated != true || !CloudIdentity.IsGoogle(principal) || !TrySubject(principal, out var subject))
            return null;
        var properties = new AuthenticationProperties { RedirectUri = CloudIdentityEndpoints.CloudReturnUrl(returnUrl) };
        properties.Items[SubjectKey] = subject;
        return properties;
    }

    internal static Task RedirectAsync(RedirectContext context)
    {
        if (context.Properties.Items.ContainsKey(SubjectKey))
        {
            context.ProtocolMessage.Prompt = "login";
            context.ProtocolMessage.SetParameter("max_age", "0");
            context.ProtocolMessage.SetParameter("claims", "{\"id_token\":{\"auth_time\":{\"essential\":true},\"amr\":{\"essential\":true}}}");
        }
        return Task.CompletedTask;
    }

    internal static Task ValidateAsync(TokenValidatedContext context)
    {
        if (context.Properties is null)
        {
            context.Fail("Authentication state is unavailable.");
            return Task.CompletedTask;
        }
        var stepUp = context.Properties.Items.TryGetValue(SubjectKey, out var expected);
        if (stepUp && (context.Principal is null || !Valid(context.Principal, expected, TimeProvider.System.GetUtcNow())))
        {
            context.Fail("Recent multifactor authentication is unavailable.");
            return Task.CompletedTask;
        }
        if (context.Principal is not null)
        {
            foreach (var identity in context.Principal.Identities)
                foreach (var claim in identity.FindAll(EvidenceClaim).ToArray())
                    identity.RemoveClaim(claim);
            if (stepUp && context.Principal.Identity is ClaimsIdentity targetIdentity)
                targetIdentity.AddClaim(new Claim(EvidenceClaim, context.Principal.FindFirst("auth_time")!.Value, ClaimValueTypes.Integer64, LocalIssuer));
        }
        return CloudIdentity.StampIssuerAsync(context, CloudIdentity.GoogleIssuer);
    }

    internal static long? GetEvidence(ClaimsPrincipal principal, DateTimeOffset now)
    {
        if (principal.Identity?.IsAuthenticated != true || !CloudIdentity.IsGoogle(principal))
            return null;
        var claims = principal.FindAll(EvidenceClaim).ToArray();
        if (claims.Length != 1 || claims[0].Issuer != LocalIssuer ||
            !long.TryParse(claims[0].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return null;
        try
        {
            var at = DateTimeOffset.FromUnixTimeSeconds(seconds);
            return at <= now.AddSeconds(30) && at >= now.Subtract(MaximumAge) ? seconds : null;
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    internal static bool Valid(ClaimsPrincipal principal, string? expectedSubject, DateTimeOffset now)
    {
        if (principal.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(expectedSubject) ||
            !TrySubject(principal, out var subject) || subject != expectedSubject)
            return false;
        var times = principal.FindAll("auth_time").Select(claim => claim.Value).ToArray();
        if (times.Length != 1 || !long.TryParse(times[0], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            return false;
        DateTimeOffset authenticatedAt;
        try
        { authenticatedAt = DateTimeOffset.FromUnixTimeSeconds(seconds); }
        catch (ArgumentOutOfRangeException) { return false; }
        if (authenticatedAt > now.AddSeconds(30) || authenticatedAt < now.Subtract(MaximumAge))
            return false;
        return principal.Claims.Any(claim => (claim.Type == "amr" || claim.Type == AuthenticationMethods) && claim.Value == "mfa");
    }

    private static bool TrySubject(ClaimsPrincipal principal, out string subject)
    {
        subject = string.Empty;
        var values = principal.Claims.Where(claim => claim.Type is ClaimTypes.NameIdentifier or "sub").Select(claim => claim.Value).Distinct(StringComparer.Ordinal).ToArray();
        if (values.Length != 1 || string.IsNullOrWhiteSpace(values[0]) || values[0].Length > 255 || values[0].Any(char.IsControl))
            return false;
        subject = values[0];
        return true;
    }
}
