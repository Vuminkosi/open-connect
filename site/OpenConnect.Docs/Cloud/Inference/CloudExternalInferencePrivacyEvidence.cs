using Microsoft.EntityFrameworkCore;

namespace OpenConnect.Docs.Cloud;

public sealed class CloudExternalInferencePrivacyEvidence(IDbContextFactory<CloudControlPlaneDbContext> factory, TimeProvider clock)
{
    public async Task AppendAsync(CloudCredentialIdentity identity, Guid requestId, string modelId, string fingerprintKeyId,
        byte[] fingerprint, string outcome, string traceId, CancellationToken cancellationToken)
    {
        if (identity.TenantId == Guid.Empty || identity.ApplicationId == Guid.Empty || requestId == Guid.Empty ||
            !CloudExternalInferenceApprovals.IsMetaModel(modelId) || !CloudRequestFingerprint.IsValidKeyId(fingerprintKeyId) ||
            fingerprint is not { Length: 32 } || outcome is not ("allowed" or "privacy_blocked" or "detector_unavailable") ||
            traceId.Length != 32 || traceId.Any(c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            throw new ArgumentException("Invalid external inference privacy observation.");
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var app = await db.Applications.FromSqlInterpolated($"""
            SELECT * FROM cloud.applications WHERE "Id" = {identity.ApplicationId} AND "TenantId" = {identity.TenantId} FOR UPDATE
            """).AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (app is null)
            throw new InvalidOperationException("Application unavailable.");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO cloud.external_inference_privacy_evidence
                ("TenantId", "ApplicationId", "RequestId", "Provider", "ModelId", "Outcome", "TraceId", "OccurredAt", "FingerprintKeyId", "RequestFingerprint")
            VALUES ({identity.TenantId}, {identity.ApplicationId}, {requestId}, {CloudExternalInferenceApprovals.MetaProvider},
                {modelId}, {outcome}, {traceId}, {clock.GetUtcNow()}, {fingerprintKeyId}, {fingerprint})
            """, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    internal static Task<bool> IsAllowedAsync(CloudControlPlaneDbContext db, Guid tenantId, Guid applicationId, Guid requestId,
        string modelId, string keyId, byte[] fingerprint, CancellationToken cancellationToken) => db.Database.SqlQuery<bool>($"""
            SELECT COALESCE((SELECT e."Outcome" = 'allowed' AND e."FingerprintKeyId" = {keyId} AND e."RequestFingerprint" = {fingerprint}
                AND e."TraceId" = (SELECT w."TraceId" FROM cloud.inference_privacy_evidence w
                    WHERE w."TenantId" = {tenantId} AND w."ApplicationId" = {applicationId} AND w."RequestId" = {requestId}
                    ORDER BY w."Sequence" DESC LIMIT 1)
                FROM cloud.external_inference_privacy_evidence e WHERE e."TenantId" = {tenantId} AND e."ApplicationId" = {applicationId}
                  AND e."RequestId" = {requestId} AND e."Provider" = {CloudExternalInferenceApprovals.MetaProvider} AND e."ModelId" = {modelId}
                ORDER BY e."Sequence" DESC LIMIT 1), false) AS "Value"
            """).SingleAsync(cancellationToken);
}
