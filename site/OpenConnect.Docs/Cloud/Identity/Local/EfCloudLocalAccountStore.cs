using System.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace OpenConnect.Docs.Cloud;

/// <summary>
/// EF Core persistence for <see cref="CloudLocalAccount"/>. E-mail values are normalized on the
/// way in and on the way out so the case-sensitive unique index can never be bypassed by casing.
/// </summary>
public sealed class EfCloudLocalAccountStore(
    IDbContextFactory<CloudControlPlaneDbContext> contextFactory,
    TimeProvider timeProvider) : ICloudLocalAccountStore
{
    private const string OwnerRole = "Owner";

    public async Task<CloudLocalAccountAuthSnapshot?> FindByNormalizedEmailAsync(
        string normalizedEmail, CancellationToken cancellationToken)
    {
        var email = CloudLocalEmail.Normalize(normalizedEmail);
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.LocalAccounts.AsNoTracking()
            .Where(account => account.EmailNormalized == email)
            .Select(account => new CloudLocalAccountAuthSnapshot(
                account.Id, account.EmailNormalized, account.EmailDisplay, account.PasswordHash,
                account.SecurityStamp, account.FailedCount, account.LockoutUntil))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<CloudLocalAccountSessionSnapshot?> FindSessionAsync(
        Guid accountId, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await db.LocalAccounts.AsNoTracking()
            .Where(account => account.Id == accountId)
            .Select(account => new CloudLocalAccountSessionSnapshot(account.Id, account.SecurityStamp))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public async Task<bool> RecordFailureAsync(Guid accountId, int expectedFailedCount, int failedCount,
        DateTimeOffset? lockoutUntil, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var updated = await db.LocalAccounts
            .Where(account => account.Id == accountId && account.FailedCount == expectedFailedCount)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(account => account.FailedCount, failedCount)
                .SetProperty(account => account.LockoutUntil, lockoutUntil)
                .SetProperty(account => account.LastFailedAt, now)
                .SetProperty(account => account.UpdatedAt, now), cancellationToken);
        return updated == 1;
    }

    public async Task ResetFailuresAsync(Guid accountId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        await db.LocalAccounts
            .Where(account => account.Id == accountId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(account => account.FailedCount, 0)
                .SetProperty(account => account.LockoutUntil, (DateTimeOffset?)null)
                .SetProperty(account => account.LastFailedAt, (DateTimeOffset?)null)
                .SetProperty(account => account.UpdatedAt, now), cancellationToken);
    }

    public async Task<CloudLocalBootstrapState> LoadBootstrapStateAsync(
        Guid tenantId, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var accounts = await db.LocalAccounts.AsNoTracking()
            .Where(account => account.IsBootstrap)
            .Select(account => new CloudLocalAccountAuthSnapshot(
                account.Id, account.EmailNormalized, account.EmailDisplay, account.PasswordHash,
                account.SecurityStamp, account.FailedCount, account.LockoutUntil))
            .Take(2)
            .ToListAsync(cancellationToken);
        if (accounts.Count > 1)
            throw new CloudLocalIdentityConfigurationException(CloudLocalIdentityCodes.BootstrapAmbiguous);
        var tenantExists = await db.Tenants.AsNoTracking()
            .AnyAsync(tenant => tenant.Id == tenantId, cancellationToken);
        return new CloudLocalBootstrapState(accounts.Count == 1 ? accounts[0] : null, tenantExists);
    }

    public async Task<CloudLocalMembershipSnapshot?> FindMembershipAsync(Guid tenantId, string subjectIssuer,
        string subjectId, string subjectHash, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var membership = await db.Memberships.AsNoTracking()
            .Where(member => member.TenantId == tenantId &&
                member.SubjectIssuer == subjectIssuer && member.SubjectId == subjectId)
            .Select(member => new { member.Role, member.Revision })
            .SingleOrDefaultAsync(cancellationToken);
        var lastRevision = await db.MembershipRevisions.AsNoTracking()
            .Where(revision => revision.TenantId == tenantId && revision.SubjectHash == subjectHash)
            .Select(revision => (int?)revision.LastRevision)
            .SingleOrDefaultAsync(cancellationToken) ?? 0;
        return membership is null
            ? null
            : new CloudLocalMembershipSnapshot(membership.Role, membership.Revision,
                Math.Max(lastRevision, membership.Revision));
    }

    public async Task ApplyBootstrapAsync(CloudLocalBootstrapPlan plan, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        var now = timeProvider.GetUtcNow();

        if (await db.Tenants.SingleOrDefaultAsync(tenant => tenant.Id == plan.TenantId, cancellationToken) is null)
        {
            db.Tenants.Add(new CloudTenant
            {
                Id = plan.TenantId,
                Name = plan.OrganizationName.Trim(),
                CreatedAt = now,
            });
        }

        CloudLocalAccount? account;
        if (plan.CreateAccount)
        {
            if (await db.LocalAccounts.AnyAsync(existing => existing.IsBootstrap, cancellationToken))
                throw new CloudLocalIdentityConfigurationException(CloudLocalIdentityCodes.BootstrapAmbiguous);
            if (string.IsNullOrEmpty(plan.PasswordHash))
                throw new CloudLocalIdentityConfigurationException(CloudLocalIdentityCodes.BootstrapWriteConflict);
            account = new CloudLocalAccount
            {
                Id = plan.AccountId,
                EmailNormalized = CloudLocalEmail.Normalize(plan.EmailNormalized),
                EmailDisplay = CloudLocalEmail.Display(plan.EmailDisplay),
                PasswordHash = plan.PasswordHash,
                SecurityStamp = plan.SecurityStamp,
                IsBootstrap = true,
                FailedCount = 0,
                LockoutUntil = null,
                LastFailedAt = null,
                PasswordUpdatedAt = now,
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.LocalAccounts.Add(account);
        }
        else
        {
            account = await db.LocalAccounts.SingleOrDefaultAsync(
                    existing => existing.Id == plan.AccountId, cancellationToken)
                ?? throw new CloudLocalIdentityConfigurationException(CloudLocalIdentityCodes.BootstrapWriteConflict);
            var changed = false;
            if (plan.PasswordHash is not null)
            {
                account.PasswordHash = plan.PasswordHash;
                account.PasswordUpdatedAt = now;
                changed = true;
            }
            if (plan.RotateSecurityStamp)
            {
                account.SecurityStamp = plan.SecurityStamp;
                changed = true;
            }
            if (plan.ClearLockout)
            {
                account.FailedCount = 0;
                account.LockoutUntil = null;
                account.LastFailedAt = null;
                changed = true;
            }
            var normalized = CloudLocalEmail.Normalize(plan.EmailNormalized);
            var display = CloudLocalEmail.Display(plan.EmailDisplay);
            if (!string.Equals(account.EmailNormalized, normalized, StringComparison.Ordinal) ||
                !string.Equals(account.EmailDisplay, display, StringComparison.Ordinal))
            {
                account.EmailNormalized = normalized;
                account.EmailDisplay = display;
                changed = true;
            }
            if (changed)
                account.UpdatedAt = now;
        }

        // Read the revision history inside this serializable transaction, before any membership
        // insert, so a re-created membership can never reuse a revision number that was already
        // handed out. MembershipRevisions.LastRevision survives membership removal, and
        // CloudApplicationGrantAuthority treats a grant as valid while its MembershipRevision
        // equals the live membership revision. Reusing the recorded number (for example revision 1
        // after a removal) would therefore make a previously invalidated grant valid again.
        var revision = await db.MembershipRevisions.SingleOrDefaultAsync(entry =>
            entry.TenantId == plan.TenantId && entry.SubjectHash == plan.SubjectHash, cancellationToken);
        var createRevision = Math.Max(1, Math.Max(plan.MembershipRevision,
            revision is null ? 0 : revision.LastRevision + 1));

        var membership = await db.Memberships.SingleOrDefaultAsync(member =>
            member.TenantId == plan.TenantId && member.SubjectIssuer == plan.SubjectIssuer &&
            member.SubjectId == plan.SubjectId, cancellationToken);
        if (membership is null)
        {
            if (plan.CreateMembership || plan.UpdateMembership)
                db.Memberships.Add(new CloudMembership
                {
                    TenantId = plan.TenantId,
                    SubjectIssuer = plan.SubjectIssuer,
                    SubjectId = plan.SubjectId,
                    Role = OwnerRole,
                    Revision = createRevision,
                    CreatedAt = now,
                });
        }
        else if (plan.CreateMembership || plan.UpdateMembership)
        {
            membership.Role = OwnerRole;
            // Never lower an existing membership revision: a lowered revision could revalidate
            // an older application grant.
            membership.Revision = Math.Max(membership.Revision, Math.Max(1, plan.MembershipRevision));
        }

        // A newly inserted membership advanced past the recorded history; keep LastRevision in step.
        var revisionValue = membership is null && (plan.CreateMembership || plan.UpdateMembership)
            ? createRevision
            : Math.Max(1, plan.MembershipRevision);
        if (revision is null)
            db.MembershipRevisions.Add(new CloudMembershipRevision
            {
                TenantId = plan.TenantId,
                SubjectHash = plan.SubjectHash,
                LastRevision = revisionValue,
            });
        else
            revision.LastRevision = Math.Max(revision.LastRevision, revisionValue);

        foreach (var action in plan.Audits)
        {
            db.AuditEvents.Add(new CloudAuditEvent
            {
                Id = Guid.NewGuid(),
                TenantId = plan.TenantId,
                SubjectIssuer = plan.SubjectIssuer,
                SubjectId = plan.SubjectId,
                ActorRole = OwnerRole,
                Action = action,
                ResourceId = action == "tenant.created"
                    ? plan.TenantId.ToString("D")
                    : plan.AccountId.ToString("N"),
                Outcome = "succeeded",
                OccurredAt = now,
            });
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new CloudLocalIdentityConfigurationException(CloudLocalIdentityCodes.BootstrapWriteConflict);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException postgres)
        {
            throw postgres.SqlState switch
            {
                PostgresErrorCodes.UniqueViolation when postgres.ConstraintName?.Contains("IsBootstrap", StringComparison.Ordinal) == true =>
                    new CloudLocalIdentityConfigurationException(CloudLocalIdentityCodes.BootstrapAmbiguous),
                PostgresErrorCodes.UniqueViolation when postgres.ConstraintName?.Contains("EmailNormalized", StringComparison.Ordinal) == true =>
                    new CloudLocalIdentityConfigurationException(CloudLocalIdentityCodes.BootstrapEmailConflict),
                PostgresErrorCodes.SerializationFailure =>
                    new CloudLocalIdentityConfigurationException(CloudLocalIdentityCodes.BootstrapWriteConflict),
                _ => new CloudLocalIdentityConfigurationException(CloudLocalIdentityCodes.BootstrapWriteConflict),
            };
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.SerializationFailure)
        {
            throw new CloudLocalIdentityConfigurationException(CloudLocalIdentityCodes.BootstrapWriteConflict);
        }
    }
}
