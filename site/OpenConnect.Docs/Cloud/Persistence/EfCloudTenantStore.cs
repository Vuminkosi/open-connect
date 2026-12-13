using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace OpenConnect.Docs.Cloud;

public sealed class EfCloudTenantStore(
    IDbContextFactory<CloudControlPlaneDbContext> contextFactory,
    TimeProvider timeProvider) : ICloudTenantStore
{
    private const string TenantOwner = "Owner";
    private static readonly string[] ApplicationAdministrators = ["Owner", "Administrator"];

    public async Task<IReadOnlyList<CloudTenantSummary>> GetTenantsAsync(CloudSubject subject, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await (
            from membership in db.Memberships.AsNoTracking()
            join tenant in db.Tenants.AsNoTracking() on membership.TenantId equals tenant.Id
            where membership.SubjectIssuer == subject.Issuer && membership.SubjectId == subject.SubjectId
            orderby tenant.Name
            select new CloudTenantSummary(tenant.Id, tenant.Name, membership.Role, tenant.CreatedAt))
            .ToListAsync(cancellationToken);
    }

    public async Task<CloudTenantSummary> CreateTenantAsync(CloudSubject subject, string name, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var now = timeProvider.GetUtcNow();
        var tenant = new CloudTenant { Id = Guid.NewGuid(), Name = name.Trim(), CreatedAt = now };
        db.Tenants.Add(tenant);
        db.Memberships.Add(new CloudMembership
        {
            TenantId = tenant.Id,
            SubjectIssuer = subject.Issuer,
            SubjectId = subject.SubjectId,
            Role = TenantOwner,
            CreatedAt = now,
        });
        db.AuditEvents.Add(CreateAudit(subject, tenant.Id, TenantOwner, "tenant.created", tenant.Id.ToString("D"), now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new CloudTenantSummary(tenant.Id, tenant.Name, TenantOwner, tenant.CreatedAt);
    }

    public async Task<IReadOnlyList<CloudMemberSummary>?> GetMembersAsync(
        CloudSubject subject, Guid tenantId, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        var authorized = await db.Memberships.AsNoTracking().AnyAsync(x => x.TenantId == tenantId &&
            x.SubjectIssuer == subject.Issuer && x.SubjectId == subject.SubjectId &&
            (x.Role == "Owner" || x.Role == "Administrator"), cancellationToken);
        if (!authorized)
            return null;
        return await db.Memberships.AsNoTracking().Where(x => x.TenantId == tenantId &&
                db.Memberships.Any(actor => actor.TenantId == tenantId && actor.SubjectIssuer == subject.Issuer &&
                    actor.SubjectId == subject.SubjectId && (actor.Role == "Owner" || actor.Role == "Administrator")))
            .OrderBy(x => x.SubjectIssuer).ThenBy(x => x.SubjectId)
            .Select(x => new CloudMemberSummary(x.SubjectIssuer, x.SubjectId, x.Role, x.CreatedAt, x.Revision))
            .ToListAsync(cancellationToken);
    }

    public async Task<CloudMemberChangeResult> ChangeMemberAsync(
        CloudSubject actor, Guid tenantId, CloudSubject target, string? role, int expectedRevision, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var actorRole = await db.Memberships.AsNoTracking().Where(x => x.TenantId == tenantId &&
            x.SubjectIssuer == actor.Issuer && x.SubjectId == actor.SubjectId).Select(x => x.Role).SingleOrDefaultAsync(cancellationToken);
        if (actorRole is null)
            return await FailAsync("not_found", null, null);
        if (actorRole != TenantOwner)
            return await FailAsync("forbidden", actorRole, null);
        var member = await db.Memberships.SingleOrDefaultAsync(x => x.TenantId == tenantId &&
            x.SubjectIssuer == target.Issuer && x.SubjectId == target.SubjectId, cancellationToken);
        if (member is null)
            return await FailAsync("not_found", actorRole, null);
        if (member.Revision != expectedRevision)
            return await FailAsync("conflict", actorRole, member.Revision);
        if (member.Revision == int.MaxValue)
            return await FailAsync("conflict", actorRole, member.Revision);
        if (member.Role == TenantOwner && role != TenantOwner &&
            await db.Memberships.CountAsync(x => x.TenantId == tenantId && x.Role == TenantOwner, cancellationToken) <= 1)
            return await FailAsync("last_owner", actorRole, null);

        var revision = member.Revision + 1;
        var previousRole = member.Role;
        var targetHash = CloudIdentityFingerprint.Compute(target);
        if (role is null)
        {
            var history = await db.MembershipRevisions.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.SubjectHash == targetHash, cancellationToken);
            if (history is null)
                db.MembershipRevisions.Add(new CloudMembershipRevision { TenantId = tenantId, SubjectHash = targetHash, LastRevision = revision });
            else
                history.LastRevision = Math.Max(history.LastRevision, revision);
            db.Memberships.Remove(member);
        }
        else
        { member.Role = role; member.Revision = revision; }
        var action = role is null ? $"membership.removed.{previousRole}" : $"membership.role_changed.{previousRole}.{role}";
        db.AuditEvents.Add(CreateAudit(actor, tenantId, actorRole, action, targetHash, timeProvider.GetUtcNow()));
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new("succeeded", role is null ? null : revision);
        }
        catch (DbUpdateConcurrencyException) { return await FailAsync("conflict", actorRole, null); }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation }) { return await FailAsync("conflict", actorRole, null); }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure }) { return await FailAsync("conflict", actorRole, null); }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.SerializationFailure) { return await FailAsync("conflict", actorRole, null); }
        async Task<CloudMemberChangeResult> FailAsync(string outcome, string? authenticatedRole, int? currentRevision)
        {
            // A separate context records conflicts even when the write transaction has aborted.
            // Unaffiliated callers cannot create tenant-scoped audit entries.
            await using var auditDb = await contextFactory.CreateDbContextAsync(cancellationToken);
            auditDb.AuditEvents.Add(new CloudAuditEvent
            {
                Id = Guid.NewGuid(),
                TenantId = authenticatedRole is null ? null : tenantId,
                SubjectIssuer = actor.Issuer,
                SubjectId = actor.SubjectId,
                ActorRole = authenticatedRole ?? "AuthenticatedUser",
                Action = "membership.change",
                ResourceId = authenticatedRole is null ? tenantId.ToString("D") : CloudIdentityFingerprint.Compute(target),
                Outcome = outcome,
                OccurredAt = timeProvider.GetUtcNow(),
            });
            await auditDb.SaveChangesAsync(cancellationToken);
            return new(outcome, currentRevision);
        }
    }

    public async Task<IReadOnlyList<CloudApplicationSummary>?> GetApplicationsAsync(
        CloudSubject subject, Guid tenantId, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        if (!await IsMemberAsync(db, subject, tenantId, cancellationToken))
        {
            return null;
        }

        return await db.Applications.AsNoTracking()
            .Where(application => application.TenantId == tenantId &&
                db.Memberships.Any(member => member.TenantId == tenantId &&
                    member.SubjectIssuer == subject.Issuer && member.SubjectId == subject.SubjectId))
            .OrderBy(application => application.Name)
            .Select(application => new CloudApplicationSummary(
                application.Id, application.TenantId, application.Name, application.Environment, application.CreatedAt))
            .ToListAsync(cancellationToken);
    }

    public async Task<(CloudApplicationSummary? Application, bool Forbidden)> CreateApplicationAsync(
        CloudSubject subject, Guid tenantId, string name, string environment, CancellationToken cancellationToken)
    {
        await using var db = await contextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, cancellationToken);
        var role = await db.Memberships.AsNoTracking()
            .Where(membership => membership.TenantId == tenantId &&
                membership.SubjectIssuer == subject.Issuer && membership.SubjectId == subject.SubjectId)
            .Select(membership => membership.Role)
            .SingleOrDefaultAsync(cancellationToken);
        if (role is null)
        {
            await RecordDeniedApplicationCreateAsync(subject, tenantId, authenticatedRole: null, outcome: "not_found", cancellationToken);
            return (null, false);
        }
        if (!ApplicationAdministrators.Contains(role, StringComparer.Ordinal))
        {
            await RecordDeniedApplicationCreateAsync(subject, tenantId, authenticatedRole: role, outcome: "forbidden", cancellationToken);
            return (null, true);
        }

        var now = timeProvider.GetUtcNow();
        var application = new CloudApplication
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            Name = name.Trim(),
            Environment = environment,
            CreatedAt = now,
        };
        db.Applications.Add(application);
        db.AuditEvents.Add(CreateAudit(subject, tenantId, role, "application.created", application.Id.ToString("D"), now));
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (new CloudApplicationSummary(application.Id, tenantId, application.Name, application.Environment, now), false);
    }

    private async Task RecordDeniedApplicationCreateAsync(
        CloudSubject subject, Guid tenantId, string? authenticatedRole, string outcome, CancellationToken cancellationToken)
    {
        // Unaffiliated callers cannot create tenant-scoped audit entries.
        await using var auditDb = await contextFactory.CreateDbContextAsync(cancellationToken);
        auditDb.AuditEvents.Add(new CloudAuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = authenticatedRole is null ? null : tenantId,
            SubjectIssuer = subject.Issuer,
            SubjectId = subject.SubjectId,
            ActorRole = authenticatedRole ?? "AuthenticatedUser",
            Action = "application.create",
            ResourceId = tenantId.ToString("D"),
            Outcome = outcome,
            OccurredAt = timeProvider.GetUtcNow(),
        });
        await auditDb.SaveChangesAsync(cancellationToken);
    }

    private static Task<bool> IsMemberAsync(
        CloudControlPlaneDbContext db, CloudSubject subject, Guid tenantId, CancellationToken cancellationToken) =>
        db.Memberships.AsNoTracking().AnyAsync(membership => membership.TenantId == tenantId &&
            membership.SubjectIssuer == subject.Issuer && membership.SubjectId == subject.SubjectId, cancellationToken);

    private static CloudAuditEvent CreateAudit(
        CloudSubject subject, Guid tenantId, string role, string action, string resourceId, DateTimeOffset now) => new()
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            SubjectIssuer = subject.Issuer,
            SubjectId = subject.SubjectId,
            ActorRole = role,
            Action = action,
            ResourceId = resourceId,
            Outcome = "succeeded",
            OccurredAt = now,
        };
}
