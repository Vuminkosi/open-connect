using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Documents;

namespace OpenConnect.Persistence.EFCore.Documents;

/// <summary>
/// EF Core implementation of <see cref="IDocumentServiceStore"/> enforcing tenant isolation,
/// optimistic concurrency on <c>TransitionVersion</c>, and idempotent job submission with fingerprint conflict detection.
/// </summary>
public sealed class EfDocumentServiceStore<TContext>(TContext context) : IDocumentServiceStore
    where TContext : DbContext
{
    public async Task<DocumentRecord> CreateDocumentAsync(DocumentRecord record, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        var entity = new DocumentEntity
        {
            TenantId = record.TenantId.Value.ToString(),
            DocumentId = record.DocumentId,
            ApplicationId = record.ApplicationId,
            OwnerPrincipalId = record.OwnerPrincipalId.Value.ToString(),
            FileName = record.FileName,
            ContentType = record.ContentType,
            SizeBytes = record.SizeBytes,
            ContentSha256 = record.ContentSha256,
            StorageObjectId = record.StorageObjectId,
            StorageVersionId = record.StorageVersionId,
            State = (int)record.State,
            TransitionVersion = record.TransitionVersion,
            ReasonCode = record.ReasonCode,
            CreatedAtUtc = record.CreatedAtUtc.UtcDateTime,
            UpdatedAtUtc = record.UpdatedAtUtc.UtcDateTime,
        };
        context.Set<DocumentEntity>().Add(entity);
        await context.SaveChangesAsync(ct).ConfigureAwait(false);
        return record;
    }

    public async Task<DocumentRecord?> GetDocumentAsync(TenantId tenantId, string documentId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(documentId))
            return null;
        var tenantKey = tenantId.Value.ToString();
        var row = await context.Set<DocumentEntity>().AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == tenantKey && x.DocumentId == documentId, ct)
            .ConfigureAwait(false);
        return row is null ? null : MapDocument(row);
    }

    public async Task<bool> TryTransitionDocumentAsync(
        TenantId tenantId,
        string documentId,
        long expectedTransitionVersion,
        DocumentLifecycleState nextState,
        string? storageObjectId,
        string? storageVersionId,
        string? reasonCode,
        DateTimeOffset updatedAtUtc,
        CancellationToken ct = default)
    {
        var tenantKey = tenantId.Value.ToString();
        var row = await context.Set<DocumentEntity>().AsTracking()
            .FirstOrDefaultAsync(x => x.TenantId == tenantKey && x.DocumentId == documentId, ct)
            .ConfigureAwait(false);
        if (row is null || row.TransitionVersion != expectedTransitionVersion)
            return false;

        var currentState = (DocumentLifecycleState)row.State;
        if (!IsAllowedDocumentTransition(currentState, nextState))
            return false;

        var updatedUtc = updatedAtUtc.UtcDateTime;
        row.State = (int)nextState;
        row.TransitionVersion = expectedTransitionVersion + 1;
        if (!string.IsNullOrWhiteSpace(storageObjectId))
            row.StorageObjectId = storageObjectId;
        if (!string.IsNullOrWhiteSpace(storageVersionId))
            row.StorageVersionId = storageVersionId;
        row.ReasonCode = reasonCode;
        row.UpdatedAtUtc = updatedUtc;

        if (nextState is DocumentLifecycleState.Deleting or DocumentLifecycleState.Deleted)
        {
            var activeJobs = await context.Set<DocumentJobEntity>().AsTracking()
                .Where(x => x.TenantId == tenantKey && x.DocumentId == documentId &&
                    (x.State == (int)DocumentJobState.Accepted ||
                     x.State == (int)DocumentJobState.Claimed ||
                     x.State == (int)DocumentJobState.Processing))
                .ToListAsync(ct)
                .ConfigureAwait(false);
            foreach (var job in activeJobs)
            {
                job.State = (int)DocumentJobState.Cancelled;
                job.TransitionVersion += 1;
                job.LeaseOwner = null;
                job.LeaseExpiresAtUtc = null;
                job.ReasonCode = "document_deleted";
                job.UpdatedAtUtc = updatedUtc;
            }

            var results = await context.Set<DocumentResultEntity>().AsTracking()
                .Where(x => x.TenantId == tenantKey && x.DocumentId == documentId)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            if (results.Count > 0)
                context.Set<DocumentResultEntity>().RemoveRange(results);
        }

        try
        {
            await context.SaveChangesAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }

    public async Task<DocumentJobSubmissionOutcome> SubmitJobAsync(DocumentJobRecord job, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        var tenantKey = job.TenantId.Value.ToString();

        var existing = await context.Set<DocumentJobEntity>().AsNoTracking()
            .FirstOrDefaultAsync(
                x => x.TenantId == tenantKey && x.DocumentId == job.DocumentId && x.IdempotencyKey == job.IdempotencyKey,
                ct)
            .ConfigureAwait(false);

        if (existing is not null)
        {
            var mapped = MapJob(existing);
            if (!string.Equals(existing.RequestFingerprint, job.RequestFingerprint, StringComparison.OrdinalIgnoreCase))
                return new DocumentJobSubmissionOutcome(mapped, Deduplicated: false, FingerprintConflict: true, ConflictReason: "idempotency_fingerprint_mismatch");
            return new DocumentJobSubmissionOutcome(mapped, Deduplicated: true, FingerprintConflict: false);
        }

        var ownsTransaction = context.Database.CurrentTransaction is null;
        await using var transaction = ownsTransaction
            ? await context.Database.BeginTransactionAsync(ct).ConfigureAwait(false)
            : null;

        // Lock and verify the document is still StoredAuthorized inside the same transaction as job insertion.
        var documentAuthorized = await context.Set<DocumentEntity>()
            .Where(x => x.TenantId == tenantKey && x.DocumentId == job.DocumentId && x.State == (int)DocumentLifecycleState.StoredAuthorized)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.State, x => x.State), ct)
            .ConfigureAwait(false);
        if (documentAuthorized == 0)
        {
            if (transaction is not null)
                await transaction.RollbackAsync(ct).ConfigureAwait(false);
            return new DocumentJobSubmissionOutcome(job, Deduplicated: false, FingerprintConflict: false, ConflictReason: "document_not_available")
            {
                DocumentUnavailable = true
            };
        }

        var entity = new DocumentJobEntity
        {
            TenantId = tenantKey,
            JobId = job.JobId,
            DocumentId = job.DocumentId,
            ApplicationId = job.ApplicationId,
            OwnerPrincipalId = job.OwnerPrincipalId.Value.ToString(),
            OperationKind = job.OperationKind,
            IdempotencyKey = job.IdempotencyKey,
            RequestFingerprint = job.RequestFingerprint,
            MaxPages = job.MaxPages,
            SchemaJson = job.SchemaJson,
            State = (int)job.State,
            TransitionVersion = job.TransitionVersion,
            AttemptCount = job.AttemptCount,
            LeaseOwner = job.LeaseOwner,
            LeaseExpiresAtUtc = job.LeaseExpiresAtUtc?.UtcDateTime,
            ResultId = job.ResultId,
            ReasonCode = job.ReasonCode,
            CreatedAtUtc = job.CreatedAtUtc.UtcDateTime,
            UpdatedAtUtc = job.UpdatedAtUtc.UtcDateTime,
        };
        context.Set<DocumentJobEntity>().Add(entity);
        try
        {
            await context.SaveChangesAsync(ct).ConfigureAwait(false);
            if (transaction is not null)
                await transaction.CommitAsync(ct).ConfigureAwait(false);
            return new DocumentJobSubmissionOutcome(job, Deduplicated: false, FingerprintConflict: false);
        }
        catch (DbUpdateException)
        {
            context.Entry(entity).State = EntityState.Detached;
            if (transaction is not null)
                await transaction.RollbackAsync(ct).ConfigureAwait(false);
            var raced = await context.Set<DocumentJobEntity>().AsNoTracking()
                .FirstOrDefaultAsync(
                    x => x.TenantId == tenantKey && x.DocumentId == job.DocumentId && x.IdempotencyKey == job.IdempotencyKey,
                    ct)
                .ConfigureAwait(false);
            if (raced is null)
                throw;
            var mapped = MapJob(raced);
            if (!string.Equals(raced.RequestFingerprint, job.RequestFingerprint, StringComparison.OrdinalIgnoreCase))
                return new DocumentJobSubmissionOutcome(mapped, Deduplicated: false, FingerprintConflict: true, ConflictReason: "idempotency_fingerprint_mismatch");
            return new DocumentJobSubmissionOutcome(mapped, Deduplicated: true, FingerprintConflict: false);
        }
    }

    public async Task<DocumentJobRecord?> GetJobAsync(TenantId tenantId, string documentId, string jobId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(documentId) || string.IsNullOrWhiteSpace(jobId))
            return null;
        var tenantKey = tenantId.Value.ToString();
        var row = await context.Set<DocumentJobEntity>().AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == tenantKey && x.DocumentId == documentId && x.JobId == jobId, ct)
            .ConfigureAwait(false);
        return row is null ? null : MapJob(row);
    }

    public async Task<bool> TryTransitionJobAsync(
        TenantId tenantId,
        string documentId,
        string jobId,
        long expectedTransitionVersion,
        DocumentJobState nextState,
        string? leaseOwner,
        DateTimeOffset? leaseExpiresAtUtc,
        string? resultId,
        string? reasonCode,
        DateTimeOffset updatedAtUtc,
        CancellationToken ct = default)
    {
        var tenantKey = tenantId.Value.ToString();
        var row = await context.Set<DocumentJobEntity>().AsTracking()
            .FirstOrDefaultAsync(x => x.TenantId == tenantKey && x.DocumentId == documentId && x.JobId == jobId, ct)
            .ConfigureAwait(false);
        if (row is null || row.TransitionVersion != expectedTransitionVersion)
            return false;

        var currentState = (DocumentJobState)row.State;
        if (!IsAllowedJobTransition(currentState, nextState))
            return false;

        row.State = (int)nextState;
        row.TransitionVersion = expectedTransitionVersion + 1;
        if (nextState == DocumentJobState.Claimed)
            row.AttemptCount++;
        row.LeaseOwner = leaseOwner;
        row.LeaseExpiresAtUtc = leaseExpiresAtUtc?.UtcDateTime;
        if (!string.IsNullOrWhiteSpace(resultId))
            row.ResultId = resultId;
        row.ReasonCode = reasonCode;
        row.UpdatedAtUtc = updatedAtUtc.UtcDateTime;

        try
        {
            await context.SaveChangesAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
    }

    public async Task<DocumentResultRecord> SaveResultAsync(DocumentResultRecord result, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        var entity = new DocumentResultEntity
        {
            TenantId = result.TenantId.Value.ToString(),
            ResultId = result.ResultId,
            JobId = result.JobId,
            DocumentId = result.DocumentId,
            ApplicationId = result.ApplicationId,
            OwnerPrincipalId = result.OwnerPrincipalId.Value.ToString(),
            Visibility = (int)result.Visibility,
            PayloadJson = result.PayloadJson,
            CitationsJson = JsonSerializer.Serialize(result.Citations),
            ContentSha256 = result.ContentSha256,
            CreatedAtUtc = result.CreatedAtUtc.UtcDateTime,
        };
        context.Set<DocumentResultEntity>().Add(entity);
        await context.SaveChangesAsync(ct).ConfigureAwait(false);
        return result;
    }

    public async Task<DocumentResultRecord?> GetResultAsync(TenantId tenantId, string documentId, string resultId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(documentId) || string.IsNullOrWhiteSpace(resultId))
            return null;
        var tenantKey = tenantId.Value.ToString();
        var doc = await context.Set<DocumentEntity>().AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == tenantKey && x.DocumentId == documentId, ct)
            .ConfigureAwait(false);
        if (doc is null || (DocumentLifecycleState)doc.State is DocumentLifecycleState.Deleting or DocumentLifecycleState.Deleted)
            return null;
        var row = await context.Set<DocumentResultEntity>().AsNoTracking()
            .FirstOrDefaultAsync(x => x.TenantId == tenantKey && x.DocumentId == documentId && x.ResultId == resultId, ct)
            .ConfigureAwait(false);
        return row is null ? null : MapResult(row);
    }

    private static bool IsAllowedDocumentTransition(DocumentLifecycleState current, DocumentLifecycleState next) =>
        (current, next) is
            (DocumentLifecycleState.Staging, DocumentLifecycleState.ScannedClean or DocumentLifecycleState.Blocked or DocumentLifecycleState.StoredAuthorized or DocumentLifecycleState.Deleting or DocumentLifecycleState.Deleted)
            or (DocumentLifecycleState.ScannedClean, DocumentLifecycleState.Blocked or DocumentLifecycleState.StoredAuthorized or DocumentLifecycleState.Deleting or DocumentLifecycleState.Deleted)
            or (DocumentLifecycleState.Blocked, DocumentLifecycleState.Deleting or DocumentLifecycleState.Deleted)
            or (DocumentLifecycleState.StoredAuthorized, DocumentLifecycleState.Deleting or DocumentLifecycleState.Deleted)
            or (DocumentLifecycleState.Deleting, DocumentLifecycleState.Deleted);

    private static bool IsAllowedJobTransition(DocumentJobState current, DocumentJobState next) =>
        (current, next) is
            (DocumentJobState.Accepted, DocumentJobState.Claimed or DocumentJobState.Processing or DocumentJobState.Succeeded or DocumentJobState.Partial or DocumentJobState.Blocked or DocumentJobState.Failed or DocumentJobState.Cancelled or DocumentJobState.Expired)
            or (DocumentJobState.Claimed, DocumentJobState.Claimed or DocumentJobState.Processing or DocumentJobState.Succeeded or DocumentJobState.Partial or DocumentJobState.Blocked or DocumentJobState.Failed or DocumentJobState.Cancelled or DocumentJobState.Expired)
            or (DocumentJobState.Processing, DocumentJobState.Claimed or DocumentJobState.Succeeded or DocumentJobState.Partial or DocumentJobState.Blocked or DocumentJobState.Failed or DocumentJobState.Cancelled or DocumentJobState.Expired);

    private static DocumentRecord MapDocument(DocumentEntity row) => new(
        DocumentId: row.DocumentId,
        TenantId: new TenantId(Ulid.Parse(row.TenantId)),
        ApplicationId: row.ApplicationId,
        OwnerPrincipalId: new PrincipalId(Ulid.Parse(row.OwnerPrincipalId)),
        FileName: row.FileName,
        ContentType: row.ContentType,
        SizeBytes: row.SizeBytes,
        ContentSha256: row.ContentSha256,
        StorageObjectId: row.StorageObjectId,
        StorageVersionId: row.StorageVersionId,
        State: (DocumentLifecycleState)row.State,
        TransitionVersion: row.TransitionVersion,
        ReasonCode: row.ReasonCode,
        CreatedAtUtc: new DateTimeOffset(DateTime.SpecifyKind(row.CreatedAtUtc, DateTimeKind.Utc)),
        UpdatedAtUtc: new DateTimeOffset(DateTime.SpecifyKind(row.UpdatedAtUtc, DateTimeKind.Utc)));

    private static DocumentJobRecord MapJob(DocumentJobEntity row) => new(
        JobId: row.JobId,
        DocumentId: row.DocumentId,
        TenantId: new TenantId(Ulid.Parse(row.TenantId)),
        ApplicationId: row.ApplicationId,
        OwnerPrincipalId: new PrincipalId(Ulid.Parse(row.OwnerPrincipalId)),
        OperationKind: row.OperationKind,
        IdempotencyKey: row.IdempotencyKey,
        RequestFingerprint: row.RequestFingerprint,
        State: (DocumentJobState)row.State,
        TransitionVersion: row.TransitionVersion,
        AttemptCount: row.AttemptCount,
        LeaseOwner: row.LeaseOwner,
        LeaseExpiresAtUtc: row.LeaseExpiresAtUtc.HasValue
            ? new DateTimeOffset(DateTime.SpecifyKind(row.LeaseExpiresAtUtc.Value, DateTimeKind.Utc))
            : null,
        ResultId: row.ResultId,
        ReasonCode: row.ReasonCode,
        CreatedAtUtc: new DateTimeOffset(DateTime.SpecifyKind(row.CreatedAtUtc, DateTimeKind.Utc)),
        UpdatedAtUtc: new DateTimeOffset(DateTime.SpecifyKind(row.UpdatedAtUtc, DateTimeKind.Utc)))
    {
        MaxPages = row.MaxPages,
        SchemaJson = row.SchemaJson
    };

    private static DocumentResultRecord MapResult(DocumentResultEntity row)
    {
        var citations = string.IsNullOrWhiteSpace(row.CitationsJson)
            ? Array.Empty<DocumentSourceCitation>()
            : JsonSerializer.Deserialize<DocumentSourceCitation[]>(row.CitationsJson) ?? Array.Empty<DocumentSourceCitation>();

        return new DocumentResultRecord(
            ResultId: row.ResultId,
            JobId: row.JobId,
            DocumentId: row.DocumentId,
            TenantId: new TenantId(Ulid.Parse(row.TenantId)),
            ApplicationId: row.ApplicationId,
            OwnerPrincipalId: new PrincipalId(Ulid.Parse(row.OwnerPrincipalId)),
            Visibility: (DocumentResultVisibility)row.Visibility,
            PayloadJson: row.PayloadJson,
            Citations: citations,
            ContentSha256: row.ContentSha256,
            CreatedAtUtc: new DateTimeOffset(DateTime.SpecifyKind(row.CreatedAtUtc, DateTimeKind.Utc)));
    }
}
