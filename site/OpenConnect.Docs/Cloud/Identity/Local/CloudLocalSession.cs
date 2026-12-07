using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;

namespace OpenConnect.Docs.Cloud;

/// <summary>
/// Claims and ticket shape for app-local sessions. The subject is the account identifier,
/// never the e-mail address, and the security stamp claim lets the cookie be revoked.
/// </summary>
public static class CloudLocalSession
{
    public const string SecurityStampClaim = "local-stamp";
    public const string ClaimIssuer = "OpenConnect.Cloud";

    public static ClaimsIdentity CreateIdentity(CloudLocalAccountAuthSnapshot account, string issuer)
    {
        ArgumentNullException.ThrowIfNull(account);
        return new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, CloudLocalEmail.ToSubjectId(account.Id), ClaimValueTypes.String, ClaimIssuer),
            new Claim(ClaimTypes.Name, account.EmailDisplay, ClaimValueTypes.String, ClaimIssuer),
            new Claim(CloudIdentity.IssuerClaim, issuer, ClaimValueTypes.String, ClaimIssuer),
            new Claim(SecurityStampClaim, account.SecurityStamp, ClaimValueTypes.String, ClaimIssuer),
        ], "OpenConnect.Cloud.Local");
    }

    public static string? GetSubject(ClaimsPrincipal principal) =>
        principal.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? principal.FindFirst("sub")?.Value;

    public static string? GetSecurityStamp(ClaimsPrincipal principal)
    {
        var claims = principal.FindAll(SecurityStampClaim)
            .Where(claim => claim.Issuer == ClaimIssuer)
            .ToArray();
        return claims.Length == 1 && !string.IsNullOrEmpty(claims[0].Value) ? claims[0].Value : null;
    }

    public static AuthenticationProperties CreateProperties(DateTimeOffset now, int sessionMinutes) => new()
    {
        IsPersistent = false,
        AllowRefresh = false,
        ExpiresUtc = now.AddMinutes(sessionMinutes),
    };
}
