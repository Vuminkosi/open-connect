namespace OpenConnect.Abstractions.Documents;

/// <summary>Hard resource ceilings enforced by the tenant-facing document service before heavy parsing.</summary>
public static class DocumentServiceLimits
{
    /// <summary>Maximum uploaded document byte size (10 MiB, matching document worker ceiling).</summary>
    public const int MaxUploadBytes = 10 * 1024 * 1024;
    /// <summary>Maximum pages accepted for extraction jobs (30 pages, matching document worker ceiling).</summary>
    public const int MaxPages = 30;
    /// <summary>Maximum UTF-8 byte size accepted for a document job schema.</summary>
    public const int MaxSchemaJsonBytes = 64 * 1024;
}

/// <summary>Durable lifecycle state of an uploaded document.</summary>
public enum DocumentLifecycleState
{
    Staging = 0,
    ScannedClean = 1,
    Blocked = 2,
    StoredAuthorized = 3,
    Deleted = 4,
    Deleting = 5
}

/// <summary>Durable lifecycle state of an asynchronous document analysis/extraction job.</summary>
public enum DocumentJobState
{
    Accepted = 0,
    Claimed = 1,
    Processing = 2,
    Succeeded = 3,
    Partial = 4,
    Blocked = 5,
    Failed = 6,
    Cancelled = 7,
    Expired = 8
}

/// <summary>Visibility policy applied to a persisted extraction result.</summary>
public enum DocumentResultVisibility
{
    Blocked = 0,
    Redacted = 1,
    AuthorizedFull = 2
}

/// <summary>Durable metadata for a tenant- and principal-owned document.</summary>
public sealed record DocumentRecord(
    string DocumentId,
    TenantId TenantId,
    string ApplicationId,
    PrincipalId OwnerPrincipalId,
    string FileName,
    string ContentType,
    long SizeBytes,
    string ContentSha256,
    string StorageObjectId,
    string StorageVersionId,
    DocumentLifecycleState State,
    long TransitionVersion,
    string? ReasonCode,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc);

/// <summary>Source span citation tying an extracted field back to a document page and character range.</summary>
public sealed record DocumentSourceCitation(
    string FieldName,
    int PageIndex,
    int StartOffset,
    int EndOffset);

/// <summary>Durable metadata for a document analysis/extraction job with idempotency and lease fencing.</summary>
public sealed record DocumentJobRecord(
    string JobId,
    string DocumentId,
    TenantId TenantId,
    string ApplicationId,
    PrincipalId OwnerPrincipalId,
    string OperationKind,
    string IdempotencyKey,
    string RequestFingerprint,
    DocumentJobState State,
    long TransitionVersion,
    int AttemptCount,
    string? LeaseOwner,
    DateTimeOffset? LeaseExpiresAtUtc,
    string? ResultId,
    string? ReasonCode,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset UpdatedAtUtc)
{
    public int MaxPages { get; init; } = DocumentServiceLimits.MaxPages;
    public string? SchemaJson { get; init; }
}

/// <summary>Durable extraction result with source citations and privacy visibility policy.</summary>
public sealed record DocumentResultRecord(
    string ResultId,
    string JobId,
    string DocumentId,
    TenantId TenantId,
    string ApplicationId,
    PrincipalId OwnerPrincipalId,
    DocumentResultVisibility Visibility,
    string PayloadJson,
    IReadOnlyList<DocumentSourceCitation> Citations,
    string ContentSha256,
    DateTimeOffset CreatedAtUtc);

/// <summary>Outcome of submitting an idempotent document job.</summary>
public sealed record DocumentJobSubmissionOutcome(
    DocumentJobRecord Job,
    bool Deduplicated,
    bool FingerprintConflict,
    string? ConflictReason = null)
{
    /// <summary>True when the target document is no longer in <see cref="DocumentLifecycleState.StoredAuthorized"/> at insert time.</summary>
    public bool DocumentUnavailable { get; init; }
}

/// <summary>Outcome of scanning and storing exact document bytes in private object storage.</summary>
public sealed record DocumentStorageWriteOutcome(
    bool Clean,
    string? ObjectId,
    string? VersionId,
    string ContentSha256,
    string ReasonCode);

/// <summary>Durable store for document metadata, idempotent jobs, and extraction results.</summary>
public interface IDocumentServiceStore
{
    Task<DocumentRecord> CreateDocumentAsync(DocumentRecord record, CancellationToken ct = default);
    Task<DocumentRecord?> GetDocumentAsync(TenantId tenantId, string documentId, CancellationToken ct = default);
    Task<bool> TryTransitionDocumentAsync(
        TenantId tenantId,
        string documentId,
        long expectedTransitionVersion,
        DocumentLifecycleState nextState,
        string? storageObjectId,
        string? storageVersionId,
        string? reasonCode,
        DateTimeOffset updatedAtUtc,
        CancellationToken ct = default);

    Task<DocumentJobSubmissionOutcome> SubmitJobAsync(DocumentJobRecord job, CancellationToken ct = default);
    Task<DocumentJobRecord?> GetJobAsync(TenantId tenantId, string documentId, string jobId, CancellationToken ct = default);
    Task<bool> TryTransitionJobAsync(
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
        CancellationToken ct = default);

    Task<DocumentResultRecord> SaveResultAsync(DocumentResultRecord result, CancellationToken ct = default);
    Task<DocumentResultRecord?> GetResultAsync(TenantId tenantId, string documentId, string resultId, CancellationToken ct = default);
}

/// <summary>Protected object storage boundary enforcing scan-before-store and exact-version read/delete.</summary>
public interface IDocumentContentStorage
{
    Task<DocumentStorageWriteOutcome> ScanAndStoreAsync(
        TenantId tenantId,
        string documentId,
        ReadOnlyMemory<byte> content,
        string contentType,
        CancellationToken ct = default);

    Task<Stream?> OpenAuthorizedVersionAsync(
        TenantId tenantId,
        string objectId,
        string versionId,
        CancellationToken ct = default);

    Task DeleteExactVersionAsync(
        TenantId tenantId,
        string objectId,
        string versionId,
        CancellationToken ct = default);
}
