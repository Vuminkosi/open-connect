using Microsoft.EntityFrameworkCore;

namespace OpenConnect.Docs.Cloud;

/// <summary>Settles expired consumed inference claims only when durable usage has been observed.</summary>
public sealed class CloudInferenceObservedRecovery(IDbContextFactory<CloudControlPlaneDbContext> factory, TimeProvider clock)
{
    private sealed class Candidate
    {
        public Guid ReservationId { get; set; }
        public Guid ClaimId { get; set; }
        public Guid DeploymentId { get; set; }
        public long InputTokens { get; set; }
        public long OutputTokens { get; set; }
    }

    public async Task<int> RecoverExpiredAsync(CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        if ((await db.Database.GetPendingMigrationsAsync(cancellationToken)).Any())
            throw new InvalidOperationException("Inference recovery requires all control-plane migrations.");
        var cutoff = clock.GetUtcNow().AddMinutes(-5);
        var candidates = await db.Database.SqlQuery<Candidate>($"""
            SELECT r."Id" AS "ReservationId", o."ClaimId", c."DeploymentId", o."InputTokens", o."OutputTokens"
            FROM cloud.quota_reservations r JOIN cloud.inference_token_observations o ON o."ReservationId" = r."Id"
            JOIN cloud.execution_consumptions c ON c."ReservationId" = r."Id" AND c."ClaimId" = o."ClaimId"
            JOIN cloud.quota_buckets b ON b."Id" = r."BucketId" AND b."TenantId" = r."TenantId" AND b."ApplicationId" = r."ApplicationId"
            WHERE r."FinalizedAt" IS NULL AND b."CapabilityId" = 'inference.chat' AND b."Unit" = 'token'
              AND r."ExpiresAt" <= {cutoff} AND r."ExpiresAt" <= clock_timestamp() - interval '5 minutes'
            ORDER BY r."ExpiresAt", r."Id" LIMIT 100
            """).ToArrayAsync(cancellationToken);
        var recovered = 0;
        foreach (var candidate in candidates)
            if (await new EfCloudInferenceTokenSettlementStore(factory, clock).RecoverAsync(candidate.ReservationId, candidate.ClaimId, candidate.DeploymentId,
                    new(candidate.InputTokens, candidate.OutputTokens), cancellationToken) == "completed")
                recovered++;
        return recovered;
    }
}
