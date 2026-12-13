using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;

namespace OpenConnect.Docs.Cloud;

internal static class EfCloudDelegatedGrantLock
{
    // Call only inside the transaction, after locking credential and application.
    internal static async Task<bool> IsAllowedAsync(CloudControlPlaneDbContext db, CloudCredential credential,
        string capability, TimeProvider clock, CancellationToken cancellationToken)
    {
        if (credential.DelegatedGrantTokenId is null && credential.DelegatedTaskId is null)
            return true;
        if (capability != "inference.chat" || credential.DelegatedGrantTokenId is not { Length: > 0 and <= 256 } token ||
            credential.DelegatedTaskId is not { Length: 26 } task || credential.ExpiresAt is not { } expiry || expiry <= clock.GetUtcNow())
            return false;
        try
        { var id = Ulid.Parse(task); if (id == default || id.ToString() != task) return false; }
        catch (FormatException) { return false; }
        var grant = await db.ApplicationGrants.FromSqlInterpolated($"SELECT * FROM cloud.application_grants WHERE \"TenantId\" = {credential.TenantId} AND \"ApplicationId\" = {credential.ApplicationId} AND \"TokenId\" = {token} FOR SHARE")
            .AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (grant is null || grant.Revoked || grant.Scope != "docs.assistant" || grant.DeviceId is not null || grant.MembershipRevision < 1 ||
            expiry > DateTimeOffset.FromUnixTimeSeconds(grant.ExpiresAtUnix))
            return false;
        var principal = await db.ApplicationPrincipals.FromSqlInterpolated($"SELECT * FROM cloud.application_principals WHERE \"TenantId\" = {grant.TenantId} AND \"ApplicationId\" = {grant.ApplicationId} AND \"PrincipalId\" = {grant.PrincipalId} FOR SHARE")
            .AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (principal is null || principal.SubjectIssuer != grant.SubjectIssuer || principal.SubjectId != grant.SubjectId)
            return false;
        var member = await db.Memberships.FromSqlInterpolated($"SELECT * FROM cloud.memberships WHERE \"TenantId\" = {grant.TenantId} AND \"SubjectIssuer\" = {grant.SubjectIssuer} AND \"SubjectId\" = {grant.SubjectId} FOR SHARE")
            .AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        return member is not null && member.Revision == grant.MembershipRevision && member.Role is "Owner" or "Administrator" &&
            expiry > clock.GetUtcNow() && grant.ExpiresAtUnix > clock.GetUtcNow().ToUnixTimeSeconds();
    }
}
