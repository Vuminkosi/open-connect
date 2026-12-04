using System.Security.Cryptography;
using System.Text;

namespace OpenConnect.Docs.Cloud;

/// <summary>
/// Deterministic tenant identifier for the single organization owned by the local bootstrap
/// account. It is derived only from the issuer so restarts always address the same row.
/// </summary>
public static class CloudLocalTenantId
{
    public const string DerivationPrefix = "openconnect.cloud.local-tenant/v1\n";

    public static Guid Compute(string issuer)
    {
        ArgumentException.ThrowIfNullOrEmpty(issuer);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(DerivationPrefix + issuer));
        return new Guid(hash.AsSpan(0, 16));
    }
}
