using Microsoft.EntityFrameworkCore;

namespace OpenConnect.Docs.Cloud;

/// <summary>Persists bounded, worker-reported usage before terminal settlement.</summary>
public sealed class CloudInferenceTokenObservation(IDbContextFactory<CloudControlPlaneDbContext> factory)
{
    private sealed class UsageRow { public Guid ClaimId { get; set; } public long InputTokens { get; set; } public long OutputTokens { get; set; } }

    public async Task<string> ObserveAsync(Guid reservationId, Guid claimId, Guid deploymentId, CloudInferenceTokenUsage usage, CancellationToken cancellationToken)
    {
        if (reservationId == Guid.Empty || claimId == Guid.Empty || deploymentId == Guid.Empty || usage is null ||
            usage.InputTokens < 0 || usage.OutputTokens < 0 || usage.InputTokens > long.MaxValue - usage.OutputTokens)
            return "invalid_request";
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var reservation = await db.QuotaReservations.FromSqlInterpolated($"SELECT * FROM cloud.quota_reservations WHERE \"Id\" = {reservationId} FOR UPDATE")
            .AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (reservation is null || !await db.ExecutionClaims.AsNoTracking().AnyAsync(x => x.ReservationId == reservationId && x.ClaimId == claimId &&
                x.DeploymentId == deploymentId && x.TenantId == reservation.TenantId && x.ApplicationId == reservation.ApplicationId, cancellationToken) ||
            !await db.ExecutionConsumptions.AsNoTracking().AnyAsync(x => x.ReservationId == reservationId && x.ClaimId == claimId && x.DeploymentId == deploymentId, cancellationToken) ||
            !await db.QuotaBuckets.AnyAsync(x => x.Id == reservation.BucketId && x.TenantId == reservation.TenantId && x.ApplicationId == reservation.ApplicationId &&
                x.CapabilityId == "inference.chat" && x.Unit == "token", cancellationToken))
            return "unavailable";
        var existing = await db.Database.SqlQuery<UsageRow>($"SELECT \"ClaimId\", \"InputTokens\", \"OutputTokens\" FROM cloud.inference_token_observations WHERE \"ReservationId\" = {reservationId}").SingleOrDefaultAsync(cancellationToken);
        if (existing is not null)
            return existing.ClaimId == claimId && existing.InputTokens == usage.InputTokens && existing.OutputTokens == usage.OutputTokens ? "already_observed" : "conflict";
        if (reservation.FinalizedAt is not null)
            return "conflict";
        if (usage.InputTokens + usage.OutputTokens > reservation.Amount)
            return "overage_requires_reconciliation";
        await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO cloud.inference_token_observations (\"ReservationId\", \"ClaimId\", \"InputTokens\", \"OutputTokens\") VALUES ({reservationId}, {claimId}, {usage.InputTokens}, {usage.OutputTokens})", cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return "observed";
    }
}
