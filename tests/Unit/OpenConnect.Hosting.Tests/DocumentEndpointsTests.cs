using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Documents;
using OpenConnect.Hosting.AspNetCore.Endpoints;
using Xunit;

namespace OpenConnect.Hosting.Tests;

public sealed class DocumentEndpointsTests
{
    private static readonly TenantId TenantA = new(Ulid.NewUlid());
    private static readonly TenantId TenantB = new(Ulid.NewUlid());
    private static readonly PrincipalId Principal1 = new(Ulid.NewUlid());
    private static readonly PrincipalId Principal2 = new(Ulid.NewUlid());
    private static readonly byte[] SamplePdf = Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj\n<<>>\nendobj\n%%EOF\n");

    [Fact]
    public async Task Upload_rejects_unmatched_storage_digest_and_failed_transition()
    {
        var store = new InMemoryDocumentServiceStore();
        var storage = new StubDocumentContentStorage { OverrideDigest = new string('0', 64) };
        var services = new ServiceCollection()
            .AddSingleton<IDocumentServiceStore>(store)
            .AddSingleton<IDocumentContentStorage>(storage)
            .BuildServiceProvider();
        var context = CreateContext(services, TenantA, Principal1, "app-1", body: SamplePdf);
        var mismatch = await DocumentEndpoints.UploadDocumentAsync(context, CancellationToken.None);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, GetStatusCode(mismatch));
        Assert.Equal(DocumentLifecycleState.Blocked, Assert.IsType<DocumentRecord>(GetValue(mismatch)).State);

        storage.OverrideDigest = null;
        store.FailDocumentTransition = true;
        context = CreateContext(services, TenantA, Principal1, "app-1", body: SamplePdf);
        var conflict = await DocumentEndpoints.UploadDocumentAsync(context, CancellationToken.None);
        Assert.Equal(StatusCodes.Status409Conflict, GetStatusCode(conflict));
    }

    [Fact]
    public async Task Upload_requires_an_application_identity()
    {
        var context = CreateContext(new ServiceCollection().BuildServiceProvider(), TenantA, Principal1, " ", body: SamplePdf);
        var result = await DocumentEndpoints.UploadDocumentAsync(context, CancellationToken.None);
        Assert.Equal(StatusCodes.Status401Unauthorized, GetStatusCode(result));
    }

    [Fact]
    public async Task Upload_accepts_host_application_claim_and_rejects_conflicting_claims()
    {
        var context = CreateContext(new ServiceCollection().BuildServiceProvider(), TenantA, Principal1, "app-1", body: SamplePdf);
        var identity = Assert.IsType<ClaimsIdentity>(context.User.Identity);
        identity.RemoveClaim(identity.FindFirst("app_id")!);
        identity.AddClaim(new Claim("application_id", "app-1"));
        var result = await DocumentEndpoints.UploadDocumentAsync(context, CancellationToken.None);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, GetStatusCode(result));

        identity.AddClaim(new Claim("app_id", "other-app"));
        result = await DocumentEndpoints.UploadDocumentAsync(context, CancellationToken.None);
        Assert.Equal(StatusCodes.Status401Unauthorized, GetStatusCode(result));
    }

    [Fact]
    public async Task Upload_job_cancel_result_content_delete_enforce_limits_idempotency_and_actor_isolation()
    {
        var store = new InMemoryDocumentServiceStore();
        var storage = new StubDocumentContentStorage();
        var services = new ServiceCollection()
            .AddSingleton<IDocumentServiceStore>(store)
            .AddSingleton<IDocumentContentStorage>(storage)
            .BuildServiceProvider();

        // 1. Oversized upload (>10 MiB) -> 413
        var oversizedCtx = CreateContext(services, TenantA, Principal1, "app-1", contentLength: DocumentServiceLimits.MaxUploadBytes + 1);
        var oversizedResult = await DocumentEndpoints.UploadDocumentAsync(oversizedCtx, CancellationToken.None);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, GetStatusCode(oversizedResult));

        // 2. Unsupported/malformed magic bytes -> 415
        var badFormatCtx = CreateContext(services, TenantA, Principal1, "app-1", body: Encoding.UTF8.GetBytes("not a pdf"));
        var badFormatResult = await DocumentEndpoints.UploadDocumentAsync(badFormatCtx, CancellationToken.None);
        Assert.Equal(StatusCodes.Status415UnsupportedMediaType, GetStatusCode(badFormatResult));

        // 3. Malware detected -> 422 Blocked
        storage.NextClean = false;
        var malwareCtx = CreateContext(services, TenantA, Principal1, "app-1", body: SamplePdf);
        var malwareResult = await DocumentEndpoints.UploadDocumentAsync(malwareCtx, CancellationToken.None);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, GetStatusCode(malwareResult));

        // 4. Clean PDF upload -> 201 Created StoredAuthorized
        storage.NextClean = true;
        var uploadCtx = CreateContext(services, TenantA, Principal1, "app-1", body: SamplePdf);
        var uploadResult = await DocumentEndpoints.UploadDocumentAsync(uploadCtx, CancellationToken.None);
        Assert.Equal(StatusCodes.Status201Created, GetStatusCode(uploadResult));
        var doc = Assert.IsType<DocumentRecord>(GetValue(uploadResult));
        Assert.Equal(DocumentLifecycleState.StoredAuthorized, doc.State);

        // 5. Submit job -> 202 Accepted; identical retry -> 200 OK; fingerprint conflict -> 409 Conflict
        var schemaJson = "{\"type\":\"object\"}";
        var jobReq = new CreateDocumentJobRequest("documents.analyze", MaxPages: 10, IdempotencyKey: "idem-1", SchemaJson: schemaJson);
        var submitCtx = CreateContext(services, TenantA, Principal1, "app-1");
        var submitRes = await DocumentEndpoints.SubmitJobAsync(doc.DocumentId, jobReq, submitCtx, CancellationToken.None);
        Assert.Equal(StatusCodes.Status202Accepted, GetStatusCode(submitRes));
        var job = Assert.IsType<DocumentJobRecord>(GetValue(submitRes));
        Assert.Equal(10, job.MaxPages);
        Assert.Equal(schemaJson, job.SchemaJson);

        var storedJob = await store.GetJobAsync(TenantA, doc.DocumentId, job.JobId);
        Assert.NotNull(storedJob);
        Assert.Equal(10, storedJob.MaxPages);
        Assert.Equal(schemaJson, storedJob.SchemaJson);

        var retryRes = await DocumentEndpoints.SubmitJobAsync(doc.DocumentId, jobReq, submitCtx, CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, GetStatusCode(retryRes));
        Assert.Equal(job.JobId, Assert.IsType<DocumentJobRecord>(GetValue(retryRes)).JobId);

        var pagesConflictRes = await DocumentEndpoints.SubmitJobAsync(doc.DocumentId, jobReq with { MaxPages = 11 }, submitCtx, CancellationToken.None);
        Assert.Equal(StatusCodes.Status409Conflict, GetStatusCode(pagesConflictRes));

        var schemaConflictRes = await DocumentEndpoints.SubmitJobAsync(doc.DocumentId, jobReq with { SchemaJson = "{\"type\":\"array\"}" }, submitCtx, CancellationToken.None);
        Assert.Equal(StatusCodes.Status409Conflict, GetStatusCode(schemaConflictRes));

        var conflictRes = await DocumentEndpoints.SubmitJobAsync(doc.DocumentId, jobReq with { OperationKind = "documents.ocr" }, submitCtx, CancellationToken.None);
        Assert.Equal(StatusCodes.Status409Conflict, GetStatusCode(conflictRes));

        var defaultResult = await DocumentEndpoints.SubmitJobAsync(
            doc.DocumentId,
            new CreateDocumentJobRequest("documents.analyze", IdempotencyKey: "idem-default"),
            submitCtx,
            CancellationToken.None);
        Assert.Equal(StatusCodes.Status202Accepted, GetStatusCode(defaultResult));
        var defaultJob = Assert.IsType<DocumentJobRecord>(GetValue(defaultResult));
        Assert.Equal(DocumentServiceLimits.MaxPages, defaultJob.MaxPages);
        Assert.Null(defaultJob.SchemaJson);

        var storedJobCount = store.JobCount;
        var invalidSchema = await DocumentEndpoints.SubmitJobAsync(
            doc.DocumentId,
            jobReq with { IdempotencyKey = "idem-invalid-schema", SchemaJson = "{" },
            submitCtx,
            CancellationToken.None);
        Assert.Equal(StatusCodes.Status400BadRequest, GetStatusCode(invalidSchema));
        Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult>(invalidSchema);
        Assert.Equal(storedJobCount, store.JobCount);

        var oversizedSchemaJson = $"{{\"value\":\"{new string('\u00E9', (DocumentServiceLimits.MaxSchemaJsonBytes / 2) + 1)}\"}}";
        Assert.True(Encoding.UTF8.GetByteCount(oversizedSchemaJson) > DocumentServiceLimits.MaxSchemaJsonBytes);
        var oversizedSchema = await DocumentEndpoints.SubmitJobAsync(
            doc.DocumentId,
            jobReq with { IdempotencyKey = "idem-oversized-schema", SchemaJson = oversizedSchemaJson },
            submitCtx,
            CancellationToken.None);
        Assert.Equal(StatusCodes.Status400BadRequest, GetStatusCode(oversizedSchema));
        Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult>(oversizedSchema);
        Assert.Equal(storedJobCount, store.JobCount);

        // 6. Same-tenant other-principal -> 403 Forbidden; cross-tenant -> 404 NotFound
        var otherPrincipalCtx = CreateContext(services, TenantA, Principal2, "app-1");
        Assert.Equal(StatusCodes.Status403Forbidden, GetStatusCode(await DocumentEndpoints.GetJobAsync(doc.DocumentId, job.JobId, otherPrincipalCtx, CancellationToken.None)));
        Assert.Equal(StatusCodes.Status403Forbidden, GetStatusCode(await DocumentEndpoints.DownloadContentAsync(doc.DocumentId, otherPrincipalCtx, CancellationToken.None)));
        Assert.Equal(StatusCodes.Status403Forbidden, GetStatusCode(await DocumentEndpoints.DeleteDocumentAsync(doc.DocumentId, otherPrincipalCtx, CancellationToken.None)));

        var otherTenantCtx = CreateContext(services, TenantB, Principal1, "app-1");
        Assert.Equal(StatusCodes.Status404NotFound, GetStatusCode(await DocumentEndpoints.GetJobAsync(doc.DocumentId, job.JobId, otherTenantCtx, CancellationToken.None)));

        // 7. Blocked result returns 422 without leaking payload; Redacted result returns 200 with citations
        var blockedResId = Ulid.NewUlid().ToString();
        await store.SaveResultAsync(new DocumentResultRecord(
            blockedResId, job.JobId, doc.DocumentId, TenantA, "app-1", Principal1,
            DocumentResultVisibility.Blocked, "{\"ssn\":\"123-45-6789\"}", [], new string('e', 64), DateTimeOffset.UtcNow));
        var blockedRes = await DocumentEndpoints.GetResultAsync(doc.DocumentId, blockedResId, submitCtx, CancellationToken.None);
        Assert.Equal(StatusCodes.Status422UnprocessableEntity, GetStatusCode(blockedRes));

        var redactedResId = Ulid.NewUlid().ToString();
        await store.SaveResultAsync(new DocumentResultRecord(
            redactedResId, job.JobId, doc.DocumentId, TenantA, "app-1", Principal1,
            DocumentResultVisibility.Redacted, "{\"vendor\":\"Acme\"}",
            [new DocumentSourceCitation("vendor", 0, 0, 4)], new string('f', 64), DateTimeOffset.UtcNow));
        var redactedRes = await DocumentEndpoints.GetResultAsync(doc.DocumentId, redactedResId, submitCtx, CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, GetStatusCode(redactedRes));

        // 8. Cancel job -> 200 Cancelled
        var cancelRes = await DocumentEndpoints.CancelJobAsync(doc.DocumentId, job.JobId, submitCtx, CancellationToken.None);
        Assert.Equal(StatusCodes.Status200OK, GetStatusCode(cancelRes));
        Assert.Equal(DocumentJobState.Cancelled, Assert.IsType<DocumentJobRecord>(GetValue(cancelRes)).State);

        // 9. Exact-version delete -> 204 NoContent, invokes storage deletion, and makes results unreadable
        var deleteRes = await DocumentEndpoints.DeleteDocumentAsync(doc.DocumentId, submitCtx, CancellationToken.None);
        Assert.Equal(StatusCodes.Status204NoContent, GetStatusCode(deleteRes));
        Assert.Single(storage.DeletedVersions);
        var resultAfterDelete = await DocumentEndpoints.GetResultAsync(doc.DocumentId, redactedResId, submitCtx, CancellationToken.None);
        Assert.Equal(StatusCodes.Status410Gone, GetStatusCode(resultAfterDelete));
    }

    [Fact]
    public async Task Delete_commits_deleting_before_storage_is_retryable_on_storage_error_and_guards_submit_race()
    {
        var store = new InMemoryDocumentServiceStore();
        var storage = new StubDocumentContentStorage();
        var services = new ServiceCollection()
            .AddSingleton<IDocumentServiceStore>(store)
            .AddSingleton<IDocumentContentStorage>(storage)
            .BuildServiceProvider();

        var uploadCtx = CreateContext(services, TenantA, Principal1, "app-1", body: SamplePdf);
        var uploadResult = await DocumentEndpoints.UploadDocumentAsync(uploadCtx, CancellationToken.None);
        Assert.Equal(StatusCodes.Status201Created, GetStatusCode(uploadResult));
        var doc = Assert.IsType<DocumentRecord>(GetValue(uploadResult));

        var ctx = CreateContext(services, TenantA, Principal1, "app-1");

        // 1. If initial Deleting transition fails, storage must NOT be touched.
        store.FailDocumentTransition = true;
        var conflictDelete = await DocumentEndpoints.DeleteDocumentAsync(doc.DocumentId, ctx, CancellationToken.None);
        Assert.Equal(StatusCodes.Status409Conflict, GetStatusCode(conflictDelete));
        Assert.Empty(storage.DeletedVersions);
        store.FailDocumentTransition = false;

        // Submit an active job and save a result before attempting delete.
        var activeJobRes = await DocumentEndpoints.SubmitJobAsync(
            doc.DocumentId,
            new CreateDocumentJobRequest("documents.ocr", IdempotencyKey: "idem-active"),
            ctx,
            CancellationToken.None);
        Assert.Equal(StatusCodes.Status202Accepted, GetStatusCode(activeJobRes));
        var activeJob = Assert.IsType<DocumentJobRecord>(GetValue(activeJobRes));

        var resultId = Ulid.NewUlid().ToString();
        await store.SaveResultAsync(new DocumentResultRecord(
            resultId, activeJob.JobId, doc.DocumentId, TenantA, "app-1", Principal1,
            DocumentResultVisibility.Redacted, "{\"vendor\":\"Acme\"}",
            [new DocumentSourceCitation("vendor", 0, 0, 4)], new string('f', 64), DateTimeOffset.UtcNow));

        // 2. If storage deletion fails, caller receives 503 (never 204), document stays in Deleting,
        //    non-terminal jobs are cancelled, results are unreadable, and a retry completes deletion.
        storage.FailDelete = true;
        var failedStorageDelete = await DocumentEndpoints.DeleteDocumentAsync(doc.DocumentId, ctx, CancellationToken.None);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, GetStatusCode(failedStorageDelete));
        var deletingDoc = await store.GetDocumentAsync(TenantA, doc.DocumentId);
        Assert.Equal(DocumentLifecycleState.Deleting, deletingDoc!.State);
        Assert.Equal(StatusCodes.Status410Gone, GetStatusCode(await DocumentEndpoints.GetResultAsync(doc.DocumentId, resultId, ctx, CancellationToken.None)));
        var cancelledJob = await store.GetJobAsync(TenantA, doc.DocumentId, activeJob.JobId);
        Assert.Equal(DocumentJobState.Cancelled, cancelledJob!.State);
        Assert.Equal("document_deleted", cancelledJob.ReasonCode);

        storage.FailDelete = false;
        var retriedDelete = await DocumentEndpoints.DeleteDocumentAsync(doc.DocumentId, ctx, CancellationToken.None);
        Assert.Equal(StatusCodes.Status204NoContent, GetStatusCode(retriedDelete));
        Assert.Single(storage.DeletedVersions);
        Assert.Equal(DocumentLifecycleState.Deleted, (await store.GetDocumentAsync(TenantA, doc.DocumentId))!.State);

        // 3. Submit/delete race: document becomes deleted after endpoint state check before store.SubmitJobAsync.
        var upload2 = await DocumentEndpoints.UploadDocumentAsync(CreateContext(services, TenantA, Principal1, "app-1", body: SamplePdf), CancellationToken.None);
        var doc2 = Assert.IsType<DocumentRecord>(GetValue(upload2));
        store.DeleteDocumentBeforeNextSubmit = true;
        var racedSubmit = await DocumentEndpoints.SubmitJobAsync(
            doc2.DocumentId,
            new CreateDocumentJobRequest("documents.analyze", IdempotencyKey: "idem-race"),
            ctx,
            CancellationToken.None);
        Assert.Equal(StatusCodes.Status409Conflict, GetStatusCode(racedSubmit));
        Assert.DoesNotContain(store.AllJobs, j => j.DocumentId == doc2.DocumentId && j.State == DocumentJobState.Accepted);
    }

    private static DefaultHttpContext CreateContext(
        IServiceProvider services,
        TenantId tenantId,
        PrincipalId principalId,
        string appId,
        byte[]? body = null,
        long? contentLength = null)
    {
        var ctx = new DefaultHttpContext { RequestServices = services };
        var identity = new ClaimsIdentity(
        [
            new Claim("tenant_id", tenantId.Value.ToString()),
            new Claim("principal_id", principalId.Value.ToString()),
            new Claim("app_id", appId),
        ], "TestAuth");
        ctx.User = new ClaimsPrincipal(identity);
        if (body is not null)
        {
            ctx.Request.Body = new MemoryStream(body);
            ctx.Request.ContentLength = contentLength ?? body.Length;
        }
        else if (contentLength.HasValue)
        {
            ctx.Request.ContentLength = contentLength.Value;
        }
        return ctx;
    }

    private static int GetStatusCode(IResult result) => result switch
    {
        IStatusCodeHttpResult s when s.StatusCode.HasValue => s.StatusCode.Value,
        Microsoft.AspNetCore.Http.HttpResults.ForbidHttpResult => StatusCodes.Status403Forbidden,
        _ => 200
    };

    private static object? GetValue(IResult result) => result is IValueHttpResult v ? v.Value : null;

    private sealed class StubDocumentContentStorage : IDocumentContentStorage
    {
        public bool NextClean { get; set; } = true;
        public string? OverrideDigest { get; set; }
        public bool FailDelete { get; set; }
        public List<(string ObjectId, string VersionId)> DeletedVersions { get; } = [];

        public Task<DocumentStorageWriteOutcome> ScanAndStoreAsync(TenantId tenantId, string documentId, ReadOnlyMemory<byte> content, string contentType, CancellationToken ct = default)
        {
            var sha = Convert.ToHexString(SHA256.HashData(content.Span)).ToLowerInvariant();
            if (!NextClean)
                return Task.FromResult(new DocumentStorageWriteOutcome(false, null, null, sha, "malware_detected"));
            return Task.FromResult(new DocumentStorageWriteOutcome(true, "obj-" + documentId, "ver-1", OverrideDigest ?? sha, "clean"));
        }

        public Task<Stream?> OpenAuthorizedVersionAsync(TenantId tenantId, string objectId, string versionId, CancellationToken ct = default) =>
            Task.FromResult<Stream?>(new MemoryStream(SamplePdf));

        public Task DeleteExactVersionAsync(TenantId tenantId, string objectId, string versionId, CancellationToken ct = default)
        {
            if (FailDelete)
                throw new InvalidOperationException("Simulated storage deletion failure.");
            DeletedVersions.Add((objectId, versionId));
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryDocumentServiceStore : IDocumentServiceStore
    {
        public bool FailDocumentTransition { get; set; }
        public bool DeleteDocumentBeforeNextSubmit { get; set; }
        public int JobCount => _jobs.Count;
        public IEnumerable<DocumentJobRecord> AllJobs => _jobs.Values;
        private readonly ConcurrentDictionary<(TenantId, string), DocumentRecord> _docs = new();
        private readonly ConcurrentDictionary<(TenantId, string, string), DocumentJobRecord> _jobs = new();
        private readonly ConcurrentDictionary<(TenantId, string, string), DocumentResultRecord> _results = new();

        public Task<DocumentRecord> CreateDocumentAsync(DocumentRecord record, CancellationToken ct = default)
        {
            _docs[(record.TenantId, record.DocumentId)] = record;
            return Task.FromResult(record);
        }

        public Task<DocumentRecord?> GetDocumentAsync(TenantId tenantId, string documentId, CancellationToken ct = default) =>
            Task.FromResult(_docs.GetValueOrDefault((tenantId, documentId)));

        public Task<bool> TryTransitionDocumentAsync(TenantId tenantId, string documentId, long expectedTransitionVersion, DocumentLifecycleState nextState, string? storageObjectId, string? storageVersionId, string? reasonCode, DateTimeOffset updatedAtUtc, CancellationToken ct = default)
        {
            if (FailDocumentTransition)
                return Task.FromResult(false);
            if (!_docs.TryGetValue((tenantId, documentId), out var current) || current.TransitionVersion != expectedTransitionVersion)
                return Task.FromResult(false);
            if (current.State == DocumentLifecycleState.Deleted)
                return Task.FromResult(false);
            _docs[(tenantId, documentId)] = current with
            {
                State = nextState,
                TransitionVersion = expectedTransitionVersion + 1,
                StorageObjectId = storageObjectId ?? current.StorageObjectId,
                StorageVersionId = storageVersionId ?? current.StorageVersionId,
                ReasonCode = reasonCode,
                UpdatedAtUtc = updatedAtUtc
            };
            if (nextState is DocumentLifecycleState.Deleting or DocumentLifecycleState.Deleted)
            {
                foreach (var entry in _jobs.Where(kv => kv.Key.Item1 == tenantId && kv.Key.Item2 == documentId &&
                    kv.Value.State is DocumentJobState.Accepted or DocumentJobState.Claimed or DocumentJobState.Processing).ToArray())
                {
                    _jobs[entry.Key] = entry.Value with
                    {
                        State = DocumentJobState.Cancelled,
                        TransitionVersion = entry.Value.TransitionVersion + 1,
                        LeaseOwner = null,
                        LeaseExpiresAtUtc = null,
                        ReasonCode = "document_deleted",
                        UpdatedAtUtc = updatedAtUtc
                    };
                }
                foreach (var key in _results.Keys.Where(k => k.Item1 == tenantId && k.Item2 == documentId).ToArray())
                {
                    _results.TryRemove(key, out _);
                }
            }
            return Task.FromResult(true);
        }

        public Task<DocumentJobSubmissionOutcome> SubmitJobAsync(DocumentJobRecord job, CancellationToken ct = default)
        {
            if (DeleteDocumentBeforeNextSubmit)
            {
                DeleteDocumentBeforeNextSubmit = false;
                if (_docs.TryGetValue((job.TenantId, job.DocumentId), out var current))
                    _docs[(job.TenantId, job.DocumentId)] = current with { State = DocumentLifecycleState.Deleted, TransitionVersion = current.TransitionVersion + 1 };
            }
            if (!_docs.TryGetValue((job.TenantId, job.DocumentId), out var doc) || doc.State != DocumentLifecycleState.StoredAuthorized)
            {
                return Task.FromResult(new DocumentJobSubmissionOutcome(job, false, false, "document_not_available")
                {
                    DocumentUnavailable = true
                });
            }
            var existing = _jobs.Values.FirstOrDefault(j => j.TenantId == job.TenantId && j.DocumentId == job.DocumentId && j.IdempotencyKey == job.IdempotencyKey);
            if (existing is not null)
            {
                if (!string.Equals(existing.RequestFingerprint, job.RequestFingerprint, StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new DocumentJobSubmissionOutcome(existing, false, true, "idempotency_fingerprint_mismatch"));
                return Task.FromResult(new DocumentJobSubmissionOutcome(existing, true, false));
            }
            _jobs[(job.TenantId, job.DocumentId, job.JobId)] = job;
            return Task.FromResult(new DocumentJobSubmissionOutcome(job, false, false));
        }

        public Task<DocumentJobRecord?> GetJobAsync(TenantId tenantId, string documentId, string jobId, CancellationToken ct = default) =>
            Task.FromResult(_jobs.GetValueOrDefault((tenantId, documentId, jobId)));

        public Task<bool> TryTransitionJobAsync(TenantId tenantId, string documentId, string jobId, long expectedTransitionVersion, DocumentJobState nextState, string? leaseOwner, DateTimeOffset? leaseExpiresAtUtc, string? resultId, string? reasonCode, DateTimeOffset updatedAtUtc, CancellationToken ct = default)
        {
            if (!_jobs.TryGetValue((tenantId, documentId, jobId), out var current) || current.TransitionVersion != expectedTransitionVersion)
                return Task.FromResult(false);
            _jobs[(tenantId, documentId, jobId)] = current with
            {
                State = nextState,
                TransitionVersion = expectedTransitionVersion + 1,
                LeaseOwner = leaseOwner,
                LeaseExpiresAtUtc = leaseExpiresAtUtc,
                ResultId = resultId ?? current.ResultId,
                ReasonCode = reasonCode,
                UpdatedAtUtc = updatedAtUtc
            };
            return Task.FromResult(true);
        }

        public Task<DocumentResultRecord> SaveResultAsync(DocumentResultRecord result, CancellationToken ct = default)
        {
            _results[(result.TenantId, result.DocumentId, result.ResultId)] = result;
            return Task.FromResult(result);
        }

        public Task<DocumentResultRecord?> GetResultAsync(TenantId tenantId, string documentId, string resultId, CancellationToken ct = default)
        {
            if (!_docs.TryGetValue((tenantId, documentId), out var doc) || doc.State is DocumentLifecycleState.Deleting or DocumentLifecycleState.Deleted)
                return Task.FromResult<DocumentResultRecord?>(null);
            return Task.FromResult(_results.GetValueOrDefault((tenantId, documentId, resultId)));
        }
    }
}
