using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;

namespace OpenConnect.Docs.Cloud;

// A delegated credential is usable only while the exact issuing grant remains current.
public sealed class CloudDelegatedCredentialAuthority(IDbContextFactory<CloudControlPlaneDbContext> factory,
    CloudApplicationGrantAuthority grants, TimeProvider clock)
{
    public async Task<bool> IsAuthorizedAsync(CloudCredential credential, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (credential.DelegatedGrantTokenId is not { Length: > 0 and <= 256 } token ||
            credential.DelegatedTaskId is not { Length: 26 } task || credential.ExpiresAt is not { } expires ||
            expires <= clock.GetUtcNow())
            return false;
        try
        { var id = Ulid.Parse(task); if (id == default || id.ToString() != task) return false; }
        catch (FormatException) { return false; }
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var grant = await db.ApplicationGrants.AsNoTracking().SingleOrDefaultAsync(item =>
            item.TenantId == credential.TenantId && item.ApplicationId == credential.ApplicationId && item.TokenId == token,
            cancellationToken);
        if (grant is null || expires > DateTimeOffset.FromUnixTimeSeconds(grant.ExpiresAtUnix))
            return false;
        return await grants.IsAuthorizedAsync(new CloudApplicationGrantCheck(grant.TenantId, grant.ApplicationId,
            grant.PrincipalId, grant.TokenId, grant.Scope, grant.DeviceId, grant.ExpiresAtUnix), cancellationToken) &&
            expires > clock.GetUtcNow();
    }
}
