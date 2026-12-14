using System.Data;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace OpenConnect.Docs.Cloud;

public sealed record CloudExternalInferenceApprovalResult(string Status, int? Revision = null);
public sealed record CloudExternalInferenceApprovalView(bool Allowed, int Revision);
public sealed record CloudExternalInferenceApprovalReadResult(string Status, CloudExternalInferenceApprovalView? Approval = null);

/// <summary>Stores application-specific approval for an external inference provider and model.</summary>
public sealed class CloudExternalInferenceApprovals(IDbContextFactory<CloudControlPlaneDbContext> factory, TimeProvider clock)
{
    public const string MetaProvider = "meta-model-api";
    public const string MetaModel = "muse-spark-1.3";
    public const string MetaContributorModel = "muse-spark-1.3-contributor";
    public const string MetaContract = "meta-contract-v1";

    public static bool IsMetaModel([NotNullWhen(true)] string? modelId) => modelId is MetaModel or MetaContributorModel;

    internal static Task<bool> LockModelApprovalAsync(CloudControlPlaneDbContext db, Guid tenantId, Guid applicationId,
        string? modelId, CancellationToken cancellationToken) => IsMetaModel(modelId)
        ? LockAllowedAsync(db, tenantId, applicationId, MetaProvider, modelId!, cancellationToken)
        : Task.FromResult(true);

    private sealed class ApprovalRow
    {
        public required string Role { get; set; }
        public bool Allowed { get; set; }
        public int Revision { get; set; }
    }

    public async Task<CloudExternalInferenceApprovalReadResult> GetAsync(CloudSubject actor, Guid tenantId, Guid applicationId,
        string provider, string modelId, CancellationToken cancellationToken)
    {
        if (actor is null || tenantId == Guid.Empty || applicationId == Guid.Empty || provider != MetaProvider ||
            !CloudInferenceModelPolicyService.ValidModelId(modelId))
            return new("invalid_request");
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var row = await db.Database.SqlQuery<ApprovalRow>($"""
            SELECT m."Role", COALESCE(p."Allowed", false) AS "Allowed", COALESCE(p."Revision", 0) AS "Revision"
            FROM cloud.memberships m JOIN cloud.applications a ON a."TenantId" = m."TenantId" AND a."Id" = {applicationId}
            LEFT JOIN cloud.external_inference_approvals p ON p."TenantId" = a."TenantId" AND p."ApplicationId" = a."Id"
                AND p."Provider" = {provider} AND p."ModelId" = {modelId}
            WHERE m."TenantId" = {tenantId} AND m."SubjectIssuer" = {actor.Issuer} AND m."SubjectId" = {actor.SubjectId}
            """).SingleOrDefaultAsync(cancellationToken);
        if (row is null)
            return new("not_found");
        return row.Role is not ("Owner" or "Administrator") ? new("forbidden") :
            new("succeeded", new(row.Allowed, row.Revision));
    }

    public async Task<CloudExternalInferenceApprovalResult> PutAsync(CloudSubject actor, Guid tenantId, Guid applicationId,
        string provider, string modelId, bool allowed, int expectedRevision, CancellationToken cancellationToken)
    {
        if (actor is null || tenantId == Guid.Empty || applicationId == Guid.Empty || provider != MetaProvider ||
            !CloudInferenceModelPolicyService.ValidModelId(modelId) || expectedRevision < 0 || expectedRevision == int.MaxValue)
            return new("invalid_request");
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        try
        {
            var member = await db.Memberships.FromSqlInterpolated($"""
                SELECT * FROM cloud.memberships WHERE "TenantId" = {tenantId} AND "SubjectIssuer" = {actor.Issuer}
                  AND "SubjectId" = {actor.SubjectId} FOR SHARE
                """).AsNoTracking().SingleOrDefaultAsync(cancellationToken);
            if (member is null)
                return new("not_found");
            if (member.Role is not ("Owner" or "Administrator"))
                return new("forbidden");
            var app = await db.Applications.FromSqlInterpolated($"""
                SELECT * FROM cloud.applications WHERE "TenantId" = {tenantId} AND "Id" = {applicationId} FOR SHARE
                """).AsNoTracking().SingleOrDefaultAsync(cancellationToken);
            if (app is null)
                return new("not_found");
            var revisions = await db.Database.SqlQuery<int>($"""
                SELECT "Revision" AS "Value" FROM cloud.external_inference_approvals
                WHERE "TenantId" = {tenantId} AND "ApplicationId" = {applicationId} AND "Provider" = {provider} AND "ModelId" = {modelId} FOR UPDATE
                """).ToListAsync(cancellationToken);
            var current = revisions.Count == 0 ? 0 : revisions[0];
            if (current != expectedRevision || current == int.MaxValue)
                return new("conflict");
            if (current == 0)
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO cloud.external_inference_approvals ("TenantId", "ApplicationId", "Provider", "ModelId", "Allowed", "Revision")
                    VALUES ({tenantId}, {applicationId}, {provider}, {modelId}, {allowed}, {1})
                    """, cancellationToken);
            else
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE cloud.external_inference_approvals SET "Allowed" = {allowed}, "Revision" = {current + 1}
                    WHERE "TenantId" = {tenantId} AND "ApplicationId" = {applicationId} AND "Provider" = {provider} AND "ModelId" = {modelId}
                    """, cancellationToken);
            db.AuditEvents.Add(new CloudAuditEvent
            {
                Id = Guid.NewGuid(),
                TenantId = tenantId,
                SubjectIssuer = actor.Issuer,
                SubjectId = actor.SubjectId,
                ActorRole = member.Role,
                Action = "application.external_inference.changed",
                ResourceId = $"{applicationId:D}:{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(provider + "/" + modelId))).ToLowerInvariant()}",
                Outcome = allowed ? "allowed" : "denied",
                TraceId = Activity.Current?.TraceId.ToString(),
                OccurredAt = clock.GetUtcNow()
            });
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new("succeeded", current + 1);
        }
        catch (Exception exception) when (IsConflict(exception)) { return new("conflict"); }
    }

    // Admission callers must hold the application's share lock until the transaction commits.
    internal static Task<bool> LockAllowedAsync(CloudControlPlaneDbContext db, Guid tenantId, Guid applicationId,
        string provider, string modelId, CancellationToken cancellationToken) => db.Database.SqlQuery<bool>($"""
            SELECT COALESCE((SELECT "Allowed" FROM cloud.external_inference_approvals
                WHERE "TenantId" = {tenantId} AND "ApplicationId" = {applicationId}
                  AND "Provider" = {provider} AND "ModelId" = {modelId} FOR SHARE), false) AS "Value"
            """).SingleAsync(cancellationToken);

    private static bool IsConflict(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.UniqueViolation })
                return true;
        return false;
    }
}
