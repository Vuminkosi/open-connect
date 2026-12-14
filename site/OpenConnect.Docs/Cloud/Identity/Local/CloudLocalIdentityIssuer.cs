using System.Text.RegularExpressions;

namespace OpenConnect.Docs.Cloud;

/// <summary>
/// Resolves and validates the local identity issuer. Local issuers are deliberately
/// distinguishable from every external OIDC issuer and from the migration-only bootstrap issuer.
/// </summary>
public static partial class CloudLocalIdentityIssuer
{
    public const string Prefix = "local:";

    /// <summary>Issuer used only by controlled migration/bootstrap tooling, never by sign-in.</summary>
    public const string BootstrapIssuer = "urn:openconnect:bootstrap";

    /// <summary>Maximum identifier length allowed after the <c>local:</c> prefix.</summary>
    public const int MaximumIdentifierLength = 254;

    [GeneratedRegex("^local:[a-z0-9]([a-z0-9.-]{0,253})$", RegexOptions.CultureInvariant)]
    private static partial Regex IssuerPattern();

    /// <summary>
    /// Uses the configured issuer when present, otherwise derives <c>local:&lt;public-host&gt;</c>.
    /// Returns <c>null</c> when neither source can provide a value.
    /// </summary>
    public static string? Resolve(string? configuredIssuer, string? publicHost)
    {
        var configured = configuredIssuer?.Trim();
        if (!string.IsNullOrEmpty(configured))
            return configured;
        var host = publicHost?.Trim();
        if (string.IsNullOrEmpty(host))
            return null;
        return Prefix + host.ToLowerInvariant();
    }

    public static bool IsValid(string? issuer) =>
        !string.IsNullOrEmpty(issuer) && issuer.Length <= Prefix.Length + MaximumIdentifierLength &&
        IssuerPattern().IsMatch(issuer);

    public static bool IsLocalIssuer(string? issuer) =>
        !string.IsNullOrEmpty(issuer) && issuer.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>
    /// True when the candidate collides with the external OIDC authority, the Google issuer,
    /// or the reserved migration bootstrap issuer.
    /// </summary>
    public static bool IsReserved(string? issuer, string? oidcAuthority) =>
        string.Equals(issuer, oidcAuthority, StringComparison.Ordinal) ||
        string.Equals(issuer, CloudIdentity.GoogleIssuer, StringComparison.Ordinal) ||
        string.Equals(issuer, BootstrapIssuer, StringComparison.Ordinal);
}
