using System.Security.Claims;

namespace OpenConnect.Hosting.AspNetCore.Messaging;

internal static class MessagingIdentityBinding
{
    internal static bool HasApplication(ClaimsPrincipal principal, string expectedApplication)
    {
        if (principal.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(expectedApplication))
            return false;
        var claims = principal.Claims.Where(claim => claim.Type is "application_id" or "app_id" or "azp").ToArray();
        return claims.Length > 0 && claims.All(claim => string.Equals(claim.Value, expectedApplication, StringComparison.Ordinal));
    }
    internal static bool TryGetCredentialExpiry(ClaimsPrincipal principal, out DateTimeOffset? expiry)
    {
        expiry = null;
        var claims = principal.FindAll("exp").ToArray();
        if (claims.Length == 0) return true;
        if (claims.Any(claim => claim.Value != claims[0].Value) ||
            !long.TryParse(claims[0].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds))
            return false;
        try { expiry = DateTimeOffset.FromUnixTimeSeconds(seconds); return true; }
        catch (ArgumentOutOfRangeException) { return false; }
    }
}
