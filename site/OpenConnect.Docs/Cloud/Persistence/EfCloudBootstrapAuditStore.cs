using Microsoft.EntityFrameworkCore;

namespace OpenConnect.Docs.Cloud;

public sealed class EfCloudBootstrapAuditStore(IDbContextFactory<CloudControlPlaneDbContext> factory, TimeProvider timeProvider)
    : ICloudBootstrapAuditStore
{
    public async Task RecordAsync(CloudSubject actor, string traceId, Guid tenantId, string capabilityId, string outcome, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        db.AuditEvents.Add(new CloudAuditEvent
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            SubjectIssuer = actor.Issuer,
            SubjectId = actor.SubjectId,
            ActorRole = "PlatformOperator",
            Action = "capability.entitlement.seeded",
            ResourceId = CloudDeploymentRegistry.ValidToken(capabilityId, 80) ? capabilityId : "invalid",
            Outcome = outcome,
            TraceId = traceId,
            OccurredAt = timeProvider.GetUtcNow(),
        });
        await db.SaveChangesAsync(cancellationToken);
    }
}
