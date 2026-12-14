using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;

namespace OpenConnect.Docs.Cloud;

public enum CloudLocalSessionValidation
{
    Invalid,
    Valid,
}

/// <summary>
/// Revalidates an already-issued local cookie against the database. Fails closed on an unknown
/// account, a rotated security stamp, or any database error. Only bounded primary-key lookups
/// are performed, and only for authenticated local sessions.
/// </summary>
public sealed class CloudLocalSessionValidator(
    ICloudLocalAccountStore store,
    CloudLocalIdentityOptions options)
{
    public async Task<CloudLocalSessionValidation> ValidateAsync(
        ClaimsPrincipal principal, string? issuer, CancellationToken cancellationToken)
    {
        if (!options.Enabled || string.IsNullOrEmpty(issuer) ||
            !string.Equals(issuer, options.Issuer, StringComparison.Ordinal))
            return CloudLocalSessionValidation.Invalid;

        var subject = CloudLocalSession.GetSubject(principal);
        var stamp = CloudLocalSession.GetSecurityStamp(principal);
        if (subject is null || stamp is null || !Guid.TryParseExact(subject, "N", out var accountId))
            return CloudLocalSessionValidation.Invalid;

        try
        {
            var state = await store.FindSessionAsync(accountId, cancellationToken);
            if (state is null)
                return CloudLocalSessionValidation.Invalid;
            return StampEquals(state.SecurityStamp, stamp)
                ? CloudLocalSessionValidation.Valid
                : CloudLocalSessionValidation.Invalid;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (CloudDatabaseFailure.IsDatabaseFailure(exception))
        {
            return CloudLocalSessionValidation.Invalid;
        }
    }

    private static bool StampEquals(string left, string right)
    {
        if (left.Length != right.Length)
            return false;
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));
    }
}
