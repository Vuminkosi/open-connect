using System.Security.Claims;
using Microsoft.EntityFrameworkCore;

namespace OpenConnect.Docs.Cloud;

public sealed record CloudInferenceUnknownUsage(Guid ReservationId, Guid ClaimId, Guid TenantId, Guid ApplicationId,
    Guid RequestId, Guid DeploymentId, DateTimeOffset ExpiresAt, long ReservedTokens);
public sealed record CloudInferenceReconciliationCursor(DateTimeOffset ExpiresAt, Guid ReservationId);
public sealed record CloudInferenceReconciliationPage(string Status, IReadOnlyList<CloudInferenceUnknownUsage>? Cases = null,
    CloudInferenceReconciliationCursor? Next = null);

public interface ICloudInferenceReconciliationReader
{
    Task<IReadOnlyList<CloudInferenceUnknownUsage>> ReadUnknownAsync(CloudInferenceReconciliationCursor? after, int count,
        DateTimeOffset cutoff, CancellationToken cancellationToken);
}

public sealed class CloudInferenceReconciliation(CloudOperatorAccess access, ICloudInferenceReconciliationReader reader, TimeProvider clock)
{
    public async Task<CloudInferenceReconciliationPage> ListUnknownAsync(ClaimsPrincipal principal,
        CloudInferenceReconciliationCursor? after, int limit, CancellationToken cancellationToken)
    {
        if (!access.IsAllowed(principal))
            return new("forbidden");
        if (limit is < 1 or > 100 || after is { ReservationId: var id } && id == Guid.Empty)
            return new("invalid_request");
        var cursor = after is null ? null : after with { ExpiresAt = after.ExpiresAt.ToUniversalTime() };
        var rows = await reader.ReadUnknownAsync(cursor, limit + 1, clock.GetUtcNow().AddMinutes(-5), cancellationToken);
        var page = rows.Take(limit).ToArray();
        var next = rows.Count > limit ? new CloudInferenceReconciliationCursor(page[^1].ExpiresAt, page[^1].ReservationId) : null;
        return new("succeeded", page, next);
    }
}

/// <summary>Reads expired consumed inference reservations without request content or credentials.</summary>
public sealed class EfCloudInferenceReconciliationReader(IDbContextFactory<CloudControlPlaneDbContext> factory) : ICloudInferenceReconciliationReader
{
    public async Task<IReadOnlyList<CloudInferenceUnknownUsage>> ReadUnknownAsync(CloudInferenceReconciliationCursor? after,
        int count, DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var cursorTime = after?.ExpiresAt;
        var cursorId = after?.ReservationId;
        return await db.Database.SqlQuery<CloudInferenceUnknownUsage>($"""
            SELECT r."Id" AS "ReservationId", c."ClaimId", r."TenantId", r."ApplicationId", r."RequestId",
                   c."DeploymentId", r."ExpiresAt", r."Amount" AS "ReservedTokens"
            FROM cloud.quota_reservations r
            JOIN cloud.quota_buckets b ON b."Id" = r."BucketId" AND b."TenantId" = r."TenantId" AND b."ApplicationId" = r."ApplicationId"
            JOIN cloud.execution_consumptions c ON c."ReservationId" = r."Id"
            WHERE b."CapabilityId" = 'inference.chat' AND b."Unit" = 'token' AND r."FinalizedAt" IS NULL
              AND r."ExpiresAt" <= {cutoff} AND r."ExpiresAt" <= clock_timestamp() - interval '5 minutes'
              AND NOT EXISTS (SELECT 1 FROM cloud.inference_token_observations o WHERE o."ReservationId" = r."Id")
              AND NOT EXISTS (SELECT 1 FROM cloud.execution_completions x WHERE x."ReservationId" = r."Id")
              AND NOT EXISTS (SELECT 1 FROM cloud.execution_abandonments x WHERE x."ReservationId" = r."Id")
              AND (CAST({cursorTime} AS timestamptz) IS NULL OR (r."ExpiresAt", r."Id") > ({cursorTime}, {cursorId}))
            ORDER BY r."ExpiresAt", r."Id" LIMIT {count}
            """).ToArrayAsync(cancellationToken);
    }
}
