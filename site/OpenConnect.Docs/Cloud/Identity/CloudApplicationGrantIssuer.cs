using System.Data;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OpenConnect.Abstractions;
using OpenConnect.Privacy;

namespace OpenConnect.Docs.Cloud;

internal sealed record CloudApplicationGrantIssueResult(string Status, string? Token = null, DateTimeOffset? ExpiresAtUtc = null);

// Only the authenticated Cloud control plane can issue this grant. The token
// itself contains no external API credential and is usable only while the
// corresponding grant and membership remain current.
internal sealed class CloudApplicationGrantIssuer(IDbContextFactory<CloudControlPlaneDbContext> factory, TimeProvider clock, byte[] signingKey) : IDisposable
{
    private const string Scope = "docs.assistant";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan DeviceLifetime = TimeSpan.FromMinutes(5);

    // The caller must first verify the approved enrollment and device proof on the
    // application gateway. The cloud independently rechecks the identity binding.
    internal async Task<CloudApplicationGrantIssueResult> IssueDeviceAsync(Guid tenantId, Guid applicationId,
        string principalId, string deviceId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (tenantId == Guid.Empty || applicationId == Guid.Empty || !CanonicalId(principalId) || !CanonicalId(deviceId) || signingKey.Length < 32)
            return new("invalid_request");
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var principal = await db.ApplicationPrincipals.AsNoTracking().SingleOrDefaultAsync(item => item.TenantId == tenantId &&
            item.ApplicationId == applicationId && item.PrincipalId == principalId, cancellationToken);
        if (principal is null || !await db.Applications.AsNoTracking().AnyAsync(app => app.TenantId == tenantId && app.Id == applicationId, cancellationToken))
            return new("not_found");
        var membership = await db.Memberships.AsNoTracking().SingleOrDefaultAsync(member => member.TenantId == tenantId &&
            member.SubjectIssuer == principal.SubjectIssuer && member.SubjectId == principal.SubjectId, cancellationToken);
        if (membership is null || membership.Role is not ("Owner" or "Administrator") || membership.Revision < 1)
            return new("forbidden");
        var now = clock.GetUtcNow();
        var expiry = DateTimeOffset.FromUnixTimeSeconds(now.Add(DeviceLifetime).ToUnixTimeSeconds());
        var tokenId = Ulid.NewUlid().ToString();
        const string deviceScope = "messaging.device";
        db.ApplicationGrants.Add(new CloudApplicationGrant
        {
            TenantId = tenantId,
            ApplicationId = applicationId,
            TokenId = tokenId,
            PrincipalId = principalId,
            SubjectIssuer = principal.SubjectIssuer,
            SubjectId = principal.SubjectId,
            MembershipRevision = membership.Revision,
            Scope = deviceScope,
            DeviceId = deviceId,
            ExpiresAtUnix = expiry.ToUnixTimeSeconds()
        });
        db.AuditEvents.Add(new CloudAuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            SubjectIssuer = principal.SubjectIssuer,
            SubjectId = principal.SubjectId,
            ActorRole = membership.Role,
            Action = "application.device_grant.issued",
            ResourceId = applicationId.ToString("D"),
            Outcome = "succeeded",
            OccurredAt = now
        });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var wire = new ApplicationGrantWire(tokenId, tenantId.ToString("D"), CloudTenantIdentity.ToHostTenantId(tenantId).Value.ToString(),
            applicationId.ToString("D"), principalId, deviceId, deviceScope, expiry.ToUnixTimeSeconds());
        return new("succeeded", ApplicationGrantToken.Sign(signingKey, wire), expiry);
    }

    private static bool CanonicalId(string? value)
    {
        if (value is not { Length: 26 })
            return false;
        try
        { var id = Ulid.Parse(value); return id != default && id.ToString() == value; }
        catch (FormatException) { return false; }
    }

    internal static CloudApplicationGrantIssuer FromFile(IDbContextFactory<CloudControlPlaneDbContext> factory, TimeProvider clock, string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new InvalidOperationException("Application grant signing configuration is invalid.");
        var key = File.ReadAllBytes(path);
        if (key.Length is < 32 or > 4096 || key.Any(value => value is < 33 or > 126))
        {
            CryptographicOperations.ZeroMemory(key);
            throw new InvalidOperationException("Application grant signing configuration is invalid.");
        }
        return new CloudApplicationGrantIssuer(factory, clock, key);
    }

    internal async Task<CloudApplicationGrantIssueResult> IssueAsync(CloudSubject subject, Guid tenantId, Guid applicationId,
        CancellationToken cancellationToken, long? strongAuthenticatedAtUnix = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (subject is null || tenantId == Guid.Empty || applicationId == Guid.Empty ||
            string.IsNullOrWhiteSpace(subject.Issuer) || subject.Issuer.Length > 2048 ||
            string.IsNullOrWhiteSpace(subject.SubjectId) || subject.SubjectId.Length > 1024 || signingKey.Length < 32)
            return new("invalid_request");
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            { return await IssueOnceAsync(subject, tenantId, applicationId, cancellationToken, strongAuthenticatedAtUnix); }
            catch (Exception exception) when (IsConcurrentConflict(exception))
            {
                if (attempt == 1)
                    return new("unavailable");
            }
        }
        return new("unavailable");
    }

    private async Task<CloudApplicationGrantIssueResult> IssueOnceAsync(CloudSubject subject, Guid tenantId, Guid applicationId,
        CancellationToken cancellationToken, long? strongAuthenticatedAtUnix)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var membership = await db.Memberships.AsNoTracking().SingleOrDefaultAsync(member => member.TenantId == tenantId &&
            member.SubjectIssuer == subject.Issuer && member.SubjectId == subject.SubjectId, cancellationToken);
        if (membership is null || !await db.Applications.AsNoTracking().AnyAsync(app => app.TenantId == tenantId && app.Id == applicationId, cancellationToken))
            return new("not_found");
        if (membership.Role is not ("Owner" or "Administrator") || membership.Revision < 1)
            return new("forbidden");
        var subjectHash = CloudIdentityFingerprint.Compute(subject);
        var principal = await db.ApplicationPrincipals.SingleOrDefaultAsync(item => item.TenantId == tenantId &&
            item.ApplicationId == applicationId && item.SubjectHash == subjectHash, cancellationToken);
        if (principal is null)
        {
            principal = new CloudApplicationPrincipal
            {
                TenantId = tenantId,
                ApplicationId = applicationId,
                PrincipalId = Ulid.NewUlid().ToString(),
                SubjectIssuer = subject.Issuer,
                SubjectId = subject.SubjectId,
                SubjectHash = subjectHash
            };
            db.ApplicationPrincipals.Add(principal);
        }
        else if (principal.SubjectIssuer != subject.Issuer || principal.SubjectId != subject.SubjectId)
            return new("unavailable");
        var now = clock.GetUtcNow();
        if (strongAuthenticatedAtUnix is { } evidence && (evidence > now.ToUnixTimeSeconds() + 30 || evidence < now.AddMinutes(-5).ToUnixTimeSeconds()))
            strongAuthenticatedAtUnix = null;
        var expiry = DateTimeOffset.FromUnixTimeSeconds(now.Add(Lifetime).ToUnixTimeSeconds());
        var tokenId = Ulid.NewUlid().ToString();
        db.ApplicationGrants.Add(new CloudApplicationGrant
        {
            TenantId = tenantId,
            ApplicationId = applicationId,
            TokenId = tokenId,
            PrincipalId = principal.PrincipalId,
            SubjectIssuer = subject.Issuer,
            SubjectId = subject.SubjectId,
            MembershipRevision = membership.Revision,
            Scope = Scope,
            ExpiresAtUnix = expiry.ToUnixTimeSeconds(),
            StrongAuthenticatedAtUnix = strongAuthenticatedAtUnix
        });
        db.AuditEvents.Add(new CloudAuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            SubjectIssuer = subject.Issuer,
            SubjectId = subject.SubjectId,
            ActorRole = membership.Role,
            Action = "application.assistant_grant.issued",
            ResourceId = applicationId.ToString("D"),
            Outcome = "succeeded",
            OccurredAt = now
        });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        var wire = new ApplicationGrantWire(tokenId, tenantId.ToString("D"), CloudTenantIdentity.ToHostTenantId(tenantId).Value.ToString(),
            applicationId.ToString("D"), principal.PrincipalId, null, Scope, expiry.ToUnixTimeSeconds());
        return new("succeeded", ApplicationGrantToken.Sign(signingKey, wire), expiry);
    }

    private static bool IsConcurrentConflict(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is PostgresException postgres && postgres.SqlState is PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected)
                return true;
        return false;
    }

    public void Dispose() => CryptographicOperations.ZeroMemory(signingKey);
}
