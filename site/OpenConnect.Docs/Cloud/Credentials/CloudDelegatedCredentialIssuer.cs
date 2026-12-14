using System.Data;
using Microsoft.EntityFrameworkCore;

namespace OpenConnect.Docs.Cloud;

internal sealed record CloudDelegatedCredentialRequest(CloudApplicationGrantCheck Grant, string TaskId);
internal sealed record CloudDelegatedCredentialResult(string Status, string? Secret = null, DateTimeOffset? ExpiresAt = null);

internal sealed class CloudDelegatedCredentialIssuer(IDbContextFactory<CloudControlPlaneDbContext> factory,
    CloudApplicationGrantAuthority authority, CloudDelegatedCredentialAuthority delegatedAuthority, TimeProvider clock)
{
    internal async Task<CloudDelegatedCredentialResult> IssueAsync(CloudDelegatedCredentialRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request is null || request.Grant is null || !await authority.IsAuthorizedAsync(request.Grant, cancellationToken))
            return new("forbidden");
        DateTimeOffset expiry;
        try
        { expiry = DateTimeOffset.FromUnixTimeSeconds(request.Grant.ExpiresAtUnix); }
        catch (ArgumentOutOfRangeException) { return new("forbidden"); }
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var application = await db.Applications.FromSqlInterpolated($"SELECT * FROM cloud.applications WHERE \"Id\" = {request.Grant.ApplicationId} AND \"TenantId\" = {request.Grant.TenantId} FOR SHARE")
            .AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (application is null)
            return new("forbidden");
        var material = CloudCredentialSecrets.Create(application.Environment);
        var credential = new CloudCredential
        {
            Id = material.Id,
            TenantId = request.Grant.TenantId,
            ApplicationId = request.Grant.ApplicationId,
            Environment = application.Environment,
            KeyHash = material.Hash,
            Fingerprint = material.Fingerprint,
            Scopes = "[\"inference.chat\"]",
            IssuedAt = clock.GetUtcNow(),
            ExpiresAt = expiry,
            DelegatedGrantTokenId = request.Grant.TokenId,
            DelegatedTaskId = request.TaskId
        };
        if (!await EfCloudDelegatedGrantLock.IsAllowedAsync(db, credential, "inference.chat", clock, cancellationToken))
            return new("forbidden");
        var exactGrant = await db.ApplicationGrants.AsNoTracking().SingleOrDefaultAsync(grant => grant.TenantId == request.Grant.TenantId &&
            grant.ApplicationId == request.Grant.ApplicationId && grant.TokenId == request.Grant.TokenId &&
            grant.PrincipalId == request.Grant.PrincipalId && grant.Scope == request.Grant.Scope &&
            grant.DeviceId == request.Grant.DeviceId && grant.ExpiresAtUnix == request.Grant.ExpiresAtUnix, cancellationToken);
        if (exactGrant is null)
            return new("forbidden");
        var snapshot = await EfCloudClaimCapabilitySnapshot.LockAsync(db, credential.TenantId, credential.ApplicationId, cancellationToken);
        if (CloudCapabilityProjection.Application(snapshot, clock.GetUtcNow()).FirstOrDefault(x => x.Id == "inference.chat") is not { ReasonCode: null })
            return new("unavailable");
        if (credential.ExpiresAt <= clock.GetUtcNow())
            return new("forbidden");
        db.Credentials.Add(credential);
        var role = await db.Memberships.AsNoTracking().Where(member => member.TenantId == exactGrant.TenantId &&
            member.SubjectIssuer == exactGrant.SubjectIssuer && member.SubjectId == exactGrant.SubjectId)
            .Select(member => member.Role).SingleAsync(cancellationToken);
        db.AuditEvents.Add(new CloudAuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = credential.TenantId,
            SubjectIssuer = exactGrant.SubjectIssuer,
            SubjectId = exactGrant.SubjectId,
            ActorRole = role,
            Action = "credential.delegated",
            ResourceId = credential.Id.ToString("D"),
            Outcome = "succeeded",
            OccurredAt = clock.GetUtcNow()
        });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        if (!await delegatedAuthority.IsAuthorizedAsync(credential, cancellationToken))
            return new("forbidden");
        return new("succeeded", material.Secret, expiry);
    }
}
