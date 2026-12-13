using Microsoft.EntityFrameworkCore;

namespace OpenConnect.Docs.Cloud;

public sealed record HostAccessIdentityProvisioningResult(bool Applied, IReadOnlyList<string> Actions);

// Idempotently provisions the reserved first-party host identity rows: the platform
// tenant, the "Documentation Assistant" application, and the host Owner membership.
public interface IHostAccessIdentityStore
{
    Task<HostAccessIdentityProvisioningResult> ReconcileAsync(CancellationToken cancellationToken);
}

// EF Core/PostgreSQL implementation. It uses INSERT ... ON CONFLICT DO NOTHING so
// concurrent or repeated reconciliation converges exactly once, and it audits each
// actual change. Revisions are never lowered.
public sealed class EfHostAccessIdentityStore(IDbContextFactory<CloudControlPlaneDbContext> factory) : IHostAccessIdentityStore
{
    private const string OwnerRole = "Owner";

    public async Task<HostAccessIdentityProvisioningResult> ReconcileAsync(CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var tenantId = HostAccessIdentities.PlatformTenantId;
        var applicationId = HostAccessIdentities.AssistantApplicationId;
        await using var db = await factory.CreateDbContextAsync(cancellationToken);

        var actions = new List<string>();
        var audits = new List<CloudAuditEvent>();
        if (await InsertTenantAsync(db, tenantId, now, cancellationToken))
        {
            actions.Add("host.tenant.provisioned");
            audits.Add(Audit("host.tenant.provisioned", tenantId.ToString("D"), now));
        }
        if (await InsertApplicationAsync(db, tenantId, applicationId, now, cancellationToken))
        {
            actions.Add("host.application.provisioned");
            audits.Add(Audit("host.application.provisioned", applicationId.ToString("D"), now));
        }
        if (await InsertMembershipAsync(db, tenantId, now, cancellationToken))
        {
            actions.Add("host.membership.provisioned");
            audits.Add(Audit("host.membership.provisioned", HostAccessIdentities.HostPrincipalId, now));
        }

        if (audits.Count > 0)
        {
            db.AuditEvents.AddRange(audits);
            await db.SaveChangesAsync(cancellationToken);
        }
        return new HostAccessIdentityProvisioningResult(actions.Count > 0, actions);
    }

    private static async Task<bool> InsertTenantAsync(CloudControlPlaneDbContext db, Guid tenantId,
        DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""INSERT INTO cloud.tenants ("Id", "Name", "CreatedAt") VALUES ({tenantId}, 'OpenConnect Platform', {now}) ON CONFLICT ("Id") DO NOTHING""",
            cancellationToken) > 0;

    private static async Task<bool> InsertApplicationAsync(CloudControlPlaneDbContext db, Guid tenantId,
        Guid applicationId, DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""INSERT INTO cloud.applications ("Id", "TenantId", "Name", "Environment", "CreatedAt") VALUES ({applicationId}, {tenantId}, 'Documentation Assistant', {HostAccessIdentities.PlatformEnvironment}, {now}) ON CONFLICT ("Id") DO NOTHING""",
            cancellationToken) > 0;

    private static async Task<bool> InsertMembershipAsync(CloudControlPlaneDbContext db, Guid tenantId,
        DateTimeOffset now, CancellationToken cancellationToken) =>
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""INSERT INTO cloud.memberships ("TenantId", "SubjectIssuer", "SubjectId", "Role", "Revision", "CreatedAt") VALUES ({tenantId}, {HostAccessIdentities.HostPrincipalIssuer}, {HostAccessIdentities.HostPrincipalId}, {OwnerRole}, 1, {now}) ON CONFLICT ("TenantId", "SubjectIssuer", "SubjectId") DO NOTHING""",
            cancellationToken) > 0;

    private static CloudAuditEvent Audit(string action, string resourceId, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        TenantId = HostAccessIdentities.PlatformTenantId,
        SubjectIssuer = HostAccessIdentities.HostPrincipalIssuer,
        SubjectId = HostAccessIdentities.HostPrincipalId,
        ActorRole = OwnerRole,
        Action = action,
        ResourceId = resourceId,
        Outcome = "succeeded",
        OccurredAt = now,
    };
}
