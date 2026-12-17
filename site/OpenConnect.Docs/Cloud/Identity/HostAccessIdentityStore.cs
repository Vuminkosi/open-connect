using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace OpenConnect.Docs.Cloud;

public sealed record HostAccessIdentityProvisioningResult(bool Applied, IReadOnlyList<string> Actions);

// Idempotently provisions the reserved first-party host identity rows: the platform
// tenant, the "Documentation Assistant" application, the host Owner membership,
// and the initial capability selections, policies, approvals, and quota buckets
// needed for deployed capabilities to execute under host access.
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

    private static readonly (string CapabilityId, string Unit, long Limit)[] DefaultQuotas =
    [
        ("inference.chat", "token", 100_000_000L),
        ("inference.liveui", "plan", 1_000_000L),
        ("inference.liveui", "token", 100_000_000L),
        ("voice.synthesize", "character", 10_000_000L),
    ];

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

        var deployments = await db.WorkerDeployments.AsNoTracking()
            .Where(deployment => deployment.Enabled)
            .ToListAsync(cancellationToken);
        if (deployments.Count > 0)
        {
            var regionsByCapability = deployments
                .GroupBy(deployment => deployment.CapabilityId, StringComparer.Ordinal)
                .ToDictionary(
                    group => group.Key,
                    group => group.Select(deployment => deployment.Region).Distinct(StringComparer.Ordinal).OrderBy(r => r, StringComparer.Ordinal).ToArray(),
                    StringComparer.Ordinal);
            foreach (var (capabilityId, regions) in regionsByCapability)
            {
                if (await EnsureCatalogRegionsVerifiedAsync(db, capabilityId, regions, cancellationToken))
                {
                    actions.Add($"host.catalog.regions.verified:{capabilityId}");
                    audits.Add(Audit("host.catalog.regions.verified", capabilityId, now));
                }
                if (await InsertTenantSelectionAsync(db, tenantId, capabilityId, cancellationToken))
                {
                    actions.Add($"host.tenant.capability.enabled:{capabilityId}");
                    audits.Add(Audit("host.tenant.capability.enabled", capabilityId, now));
                }
                if (await InsertApplicationSelectionAsync(db, tenantId, applicationId, capabilityId, cancellationToken))
                {
                    actions.Add($"host.application.capability.enabled:{capabilityId}");
                    audits.Add(Audit("host.application.capability.enabled", capabilityId, now));
                }
            }

            var allRegions = deployments.Select(deployment => deployment.Region)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(region => region, StringComparer.Ordinal)
                .ToArray();
            if (allRegions.Length > 0 && await InsertRegionPolicyAsync(db, tenantId, allRegions, cancellationToken))
            {
                actions.Add("host.region.policy.provisioned");
                audits.Add(Audit("host.region.policy.provisioned", tenantId.ToString("D"), now));
            }

            var inferenceModels = deployments
                .Where(deployment => deployment.CapabilityId == "inference.chat" && !string.IsNullOrWhiteSpace(deployment.ModelId))
                .Select(deployment => deployment.ModelId!)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(model => model, StringComparer.Ordinal)
                .ToArray();
            if (inferenceModels.Length > 0)
            {
                if (await InsertInferenceModelPolicyAsync(db, tenantId, inferenceModels, cancellationToken))
                {
                    actions.Add("host.inference.model.policy.provisioned");
                    audits.Add(Audit("host.inference.model.policy.provisioned", tenantId.ToString("D"), now));
                }
                foreach (var modelId in inferenceModels.Where(CloudExternalInferenceApprovals.IsMetaModel))
                {
                    if (await InsertExternalInferenceApprovalAsync(db, tenantId, applicationId, modelId, cancellationToken))
                    {
                        actions.Add($"host.external.inference.approved:{modelId}");
                        audits.Add(Audit("host.external.inference.approved", modelId, now));
                    }
                }
            }

            var periodStart = new DateTimeOffset(now.Year, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var periodEnd = periodStart.AddYears(1);
            foreach (var (capabilityId, unit, limit) in DefaultQuotas)
            {
                if (!regionsByCapability.ContainsKey(capabilityId))
                    continue;
                if (await EnsureActiveQuotaBucketAsync(db, tenantId, applicationId, capabilityId, unit, periodStart, periodEnd, limit, now, cancellationToken))
                {
                    actions.Add($"host.quota.provisioned:{capabilityId}:{unit}");
                    audits.Add(Audit("host.quota.provisioned", $"{capabilityId}:{unit}", now));
                }
            }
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

    private static async Task<bool> EnsureCatalogRegionsVerifiedAsync(CloudControlPlaneDbContext db, string capabilityId,
        string[] regions, CancellationToken cancellationToken)
    {
        var regionsJson = JsonSerializer.Serialize(regions);
        return await db.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE cloud.capabilities SET "AllowedRegions" = CAST({regionsJson} AS jsonb), "AllowedRegionsVerified" = TRUE WHERE "Id" = {capabilityId} AND "AllowedRegionsVerified" = FALSE""",
            cancellationToken) > 0;
    }

    private static async Task<bool> InsertTenantSelectionAsync(CloudControlPlaneDbContext db, Guid tenantId,
        string capabilityId, CancellationToken cancellationToken) =>
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""INSERT INTO cloud.tenant_capability_selections ("TenantId", "CapabilityId", "Enabled", "Revision") VALUES ({tenantId}, {capabilityId}, TRUE, 1) ON CONFLICT ("TenantId", "CapabilityId") DO NOTHING""",
            cancellationToken) > 0;

    private static async Task<bool> InsertApplicationSelectionAsync(CloudControlPlaneDbContext db, Guid tenantId,
        Guid applicationId, string capabilityId, CancellationToken cancellationToken) =>
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""INSERT INTO cloud.application_capability_selections ("TenantId", "ApplicationId", "CapabilityId", "Enabled", "Revision") VALUES ({tenantId}, {applicationId}, {capabilityId}, TRUE, 1) ON CONFLICT ("TenantId", "ApplicationId", "CapabilityId") DO NOTHING""",
            cancellationToken) > 0;

    private static async Task<bool> InsertRegionPolicyAsync(CloudControlPlaneDbContext db, Guid tenantId,
        string[] regions, CancellationToken cancellationToken)
    {
        var regionsJson = JsonSerializer.Serialize(regions);
        return await db.Database.ExecuteSqlInterpolatedAsync(
            $"""INSERT INTO cloud.region_policies ("TenantId", "AllowedRegions", "Revision") VALUES ({tenantId}, CAST({regionsJson} AS jsonb), 1) ON CONFLICT ("TenantId") DO NOTHING""",
            cancellationToken) > 0;
    }

    private static async Task<bool> InsertInferenceModelPolicyAsync(CloudControlPlaneDbContext db, Guid tenantId,
        string[] models, CancellationToken cancellationToken)
    {
        var modelsJson = JsonSerializer.Serialize(models);
        return await db.Database.ExecuteSqlInterpolatedAsync(
            $"""INSERT INTO cloud.inference_model_policies ("TenantId", "AllowedModels", "Revision") VALUES ({tenantId}, CAST({modelsJson} AS jsonb), 1) ON CONFLICT ("TenantId") DO NOTHING""",
            cancellationToken) > 0;
    }

    private static async Task<bool> InsertExternalInferenceApprovalAsync(CloudControlPlaneDbContext db, Guid tenantId,
        Guid applicationId, string modelId, CancellationToken cancellationToken) =>
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"""INSERT INTO cloud.external_inference_approvals ("TenantId", "ApplicationId", "Provider", "ModelId", "Allowed", "Revision") VALUES ({tenantId}, {applicationId}, {CloudExternalInferenceApprovals.MetaProvider}, {modelId}, TRUE, 1) ON CONFLICT ("TenantId", "ApplicationId", "Provider", "ModelId") DO NOTHING""",
            cancellationToken) > 0;

    private static async Task<bool> EnsureActiveQuotaBucketAsync(CloudControlPlaneDbContext db, Guid tenantId,
        Guid applicationId, string capabilityId, string unit, DateTimeOffset periodStart, DateTimeOffset periodEnd,
        long limit, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var hasActive = await db.QuotaBuckets.AsNoTracking().AnyAsync(
            bucket => bucket.TenantId == tenantId && bucket.ApplicationId == applicationId &&
                bucket.CapabilityId == capabilityId && bucket.Unit == unit &&
                bucket.PeriodStart <= now && bucket.PeriodEnd > now,
            cancellationToken);
        if (hasActive)
            return false;
        var bucketId = Guid.NewGuid();
        return await db.Database.ExecuteSqlInterpolatedAsync(
            $"""INSERT INTO cloud.quota_buckets ("Id", "TenantId", "ApplicationId", "CapabilityId", "Unit", "PeriodStart", "PeriodEnd", "Limit", "Consumed", "Reserved", "Revision") VALUES ({bucketId}, {tenantId}, {applicationId}, {capabilityId}, {unit}, {periodStart}, {periodEnd}, {limit}, 0, 0, 1) ON CONFLICT ("TenantId", "ApplicationId", "CapabilityId", "Unit", "PeriodStart") DO NOTHING""",
            cancellationToken) > 0;
    }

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
