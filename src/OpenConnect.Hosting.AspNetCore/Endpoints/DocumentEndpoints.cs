using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Documents;

namespace OpenConnect.Hosting.AspNetCore.Endpoints;

/// <summary>Request payload for submitting a durable document extraction/analysis job.</summary>
public sealed record CreateDocumentJobRequest(
    string OperationKind,
    int? MaxPages = null,
    string? IdempotencyKey = null,
    string? SchemaJson = null);

/// <summary>
/// Authenticated, tenant- and principal-scoped HTTP handlers for <c>/openconnect/v1/documents</c> (D1).
/// Enforces bounded uploads (10 MiB), magic-byte validation, scan-before-store, idempotent job submission
/// with fingerprint conflict detection (409), source citations, and exact-version deletion.
/// </summary>
internal static class DocumentEndpoints
{
    private static readonly HashSet<string> AllowedOperations = new(StringComparer.Ordinal)
    {
        "documents.ocr",
        "documents.fields",
        "documents.layout",
        "documents.tables",
        "documents.analyze"
    };

    private static readonly HashSet<DocumentJobState> TerminalJobStates =
    [
        DocumentJobState.Succeeded,
        DocumentJobState.Partial,
        DocumentJobState.Blocked,
        DocumentJobState.Failed,
        DocumentJobState.Cancelled,
        DocumentJobState.Expired
    ];

    public static async Task<IResult> UploadDocumentAsync(HttpContext context, CancellationToken ct)
    {
        if (!TryExtractAuthenticatedOwner(context.User, out var tenantId, out var principalId, out var applicationId))
            return Results.Unauthorized();

        var store = context.RequestServices.GetService<IDocumentServiceStore>();
        var storage = context.RequestServices.GetService<IDocumentContentStorage>();
        if (store is null || storage is null)
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Document service is not configured.");

        if (context.Request.ContentLength is long cl && cl > DocumentServiceLimits.MaxUploadBytes)
            return Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "Document exceeds 10 MiB upload ceiling.");

        var fileName = context.Request.Headers["X-OpenConnect-File-Name"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(fileName) || fileName.Length > 256)
            fileName = "document.bin";

        byte[] content;
        using (var ms = new MemoryStream())
        {
            var buffer = new byte[64 * 1024];
            long total = 0;
            while (true)
            {
                var read = await context.Request.Body.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (read == 0)
                    break;
                total += read;
                if (total > DocumentServiceLimits.MaxUploadBytes)
                    return Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "Document exceeds 10 MiB upload ceiling.");
                ms.Write(buffer, 0, read);
            }
            content = ms.ToArray();
        }

        if (content.Length == 0)
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Document payload cannot be empty.");

        var detectedContentType = SniffSupportedDocumentMime(content);
        if (detectedContentType is null)
            return Results.Problem(statusCode: StatusCodes.Status415UnsupportedMediaType, title: "Unsupported or malformed document format.");

        var now = DateTimeOffset.UtcNow;
        var documentId = Ulid.NewUlid().ToString();
        var sha256 = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

        // Persist Staging metadata BEFORE exposing any upload ID or touching object storage.
        var staging = new DocumentRecord(
            DocumentId: documentId,
            TenantId: tenantId,
            ApplicationId: applicationId,
            OwnerPrincipalId: principalId,
            FileName: fileName,
            ContentType: detectedContentType,
            SizeBytes: content.Length,
            ContentSha256: sha256,
            StorageObjectId: string.Empty,
            StorageVersionId: string.Empty,
            State: DocumentLifecycleState.Staging,
            TransitionVersion: 1,
            ReasonCode: "staging",
            CreatedAtUtc: now,
            UpdatedAtUtc: now);
        await store.CreateDocumentAsync(staging, ct).ConfigureAwait(false);

        DocumentStorageWriteOutcome writeOutcome;
        try
        {
            writeOutcome = await storage.ScanAndStoreAsync(tenantId, documentId, content, detectedContentType, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            await store.TryTransitionDocumentAsync(tenantId, documentId, 1, DocumentLifecycleState.Blocked,
                null, null, "scanner_or_storage_unavailable", DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Document scan or storage unavailable.");
        }

        if (!writeOutcome.Clean || string.IsNullOrWhiteSpace(writeOutcome.ObjectId) || string.IsNullOrWhiteSpace(writeOutcome.VersionId)
            || !string.Equals(writeOutcome.ContentSha256, sha256, StringComparison.OrdinalIgnoreCase))
        {
            await store.TryTransitionDocumentAsync(tenantId, documentId, 1, DocumentLifecycleState.Blocked,
                null, null, writeOutcome.Clean ? "storage_integrity_failed" : writeOutcome.ReasonCode, DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
            var blocked = await store.GetDocumentAsync(tenantId, documentId, ct).ConfigureAwait(false);
            return Results.Json(blocked, statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        var transitioned = await store.TryTransitionDocumentAsync(tenantId, documentId, 1, DocumentLifecycleState.StoredAuthorized,
            writeOutcome.ObjectId, writeOutcome.VersionId, "stored_authorized", DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
        if (!transitioned)
            return Results.Conflict(new { error = "document_transition_conflict" });
        var stored = await store.GetDocumentAsync(tenantId, documentId, ct).ConfigureAwait(false);
        if (stored is null || stored.State != DocumentLifecycleState.StoredAuthorized)
            return Results.Conflict(new { error = "document_transition_conflict" });
        return Results.Created($"/openconnect/v1/documents/{documentId}", stored);
    }

    public static async Task<IResult> SubmitJobAsync(string id, CreateDocumentJobRequest request, HttpContext context, CancellationToken ct)
    {
        if (!TryExtractAuthenticatedOwner(context.User, out var tenantId, out var principalId, out var applicationId))
            return Results.Unauthorized();

        var store = context.RequestServices.GetService<IDocumentServiceStore>();
        if (store is null)
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Document service is not configured.");

        if (request is null || string.IsNullOrWhiteSpace(request.OperationKind) || !AllowedOperations.Contains(request.OperationKind))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Unsupported document operation kind.");

        var maxPages = request.MaxPages ?? DocumentServiceLimits.MaxPages;
        if (maxPages is <= 0 or > DocumentServiceLimits.MaxPages)
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: $"MaxPages must be between 1 and {DocumentServiceLimits.MaxPages}.");

        var schemaJson = request.SchemaJson;
        if (schemaJson is not null)
        {
            if (Encoding.UTF8.GetByteCount(schemaJson) > DocumentServiceLimits.MaxSchemaJsonBytes)
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: $"SchemaJson must not exceed {DocumentServiceLimits.MaxSchemaJsonBytes} UTF-8 bytes.");

            try
            {
                using (JsonDocument.Parse(schemaJson))
                { }
            }
            catch (JsonException)
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "SchemaJson must contain valid JSON.");
            }
        }

        var idempotencyKey = context.Request.Headers["Idempotency-Key"].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            idempotencyKey = request.IdempotencyKey;
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 128)
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Idempotency-Key is required.");

        var doc = await store.GetDocumentAsync(tenantId, id, ct).ConfigureAwait(false);
        if (doc is null)
            return Results.NotFound();
        if (doc.OwnerPrincipalId != principalId || !string.Equals(doc.ApplicationId, applicationId, StringComparison.Ordinal))
            return Results.Forbid();
        if (doc.State != DocumentLifecycleState.StoredAuthorized)
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Document is not in StoredAuthorized state.");

        var fingerprintInput = $"{doc.DocumentId}|{doc.ContentSha256}|{doc.StorageVersionId}|{request.OperationKind}|{maxPages}|{schemaJson ?? string.Empty}";
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprintInput))).ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;
        var job = new DocumentJobRecord(
            JobId: Ulid.NewUlid().ToString(),
            DocumentId: doc.DocumentId,
            TenantId: tenantId,
            ApplicationId: applicationId,
            OwnerPrincipalId: principalId,
            OperationKind: request.OperationKind,
            IdempotencyKey: idempotencyKey.Trim(),
            RequestFingerprint: fingerprint,
            State: DocumentJobState.Accepted,
            TransitionVersion: 1,
            AttemptCount: 0,
            LeaseOwner: null,
            LeaseExpiresAtUtc: null,
            ResultId: null,
            ReasonCode: "accepted",
            CreatedAtUtc: now,
            UpdatedAtUtc: now)
        {
            MaxPages = maxPages,
            SchemaJson = schemaJson
        };

        var outcome = await store.SubmitJobAsync(job, ct).ConfigureAwait(false);
        if (outcome.DocumentUnavailable)
            return Results.Conflict(new { error = outcome.ConflictReason ?? "document_not_available" });
        if (outcome.FingerprintConflict)
            return Results.Conflict(new { error = outcome.ConflictReason ?? "idempotency_fingerprint_mismatch", jobId = outcome.Job.JobId });

        return outcome.Deduplicated
            ? Results.Ok(outcome.Job)
            : Results.Accepted($"/openconnect/v1/documents/{doc.DocumentId}/jobs/{outcome.Job.JobId}", outcome.Job);
    }

    public static async Task<IResult> GetJobAsync(string id, string jobId, HttpContext context, CancellationToken ct)
    {
        if (!TryExtractAuthenticatedOwner(context.User, out var tenantId, out var principalId, out var applicationId))
            return Results.Unauthorized();

        var store = context.RequestServices.GetService<IDocumentServiceStore>();
        if (store is null)
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Document service is not configured.");

        var job = await store.GetJobAsync(tenantId, id, jobId, ct).ConfigureAwait(false);
        if (job is null)
            return Results.NotFound();
        if (job.OwnerPrincipalId != principalId || !string.Equals(job.ApplicationId, applicationId, StringComparison.Ordinal))
            return Results.Forbid();

        return Results.Ok(job);
    }

    public static async Task<IResult> CancelJobAsync(string id, string jobId, HttpContext context, CancellationToken ct)
    {
        if (!TryExtractAuthenticatedOwner(context.User, out var tenantId, out var principalId, out var applicationId))
            return Results.Unauthorized();

        var store = context.RequestServices.GetService<IDocumentServiceStore>();
        if (store is null)
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Document service is not configured.");

        var job = await store.GetJobAsync(tenantId, id, jobId, ct).ConfigureAwait(false);
        if (job is null)
            return Results.NotFound();
        if (job.OwnerPrincipalId != principalId || !string.Equals(job.ApplicationId, applicationId, StringComparison.Ordinal))
            return Results.Forbid();
        if (TerminalJobStates.Contains(job.State))
            return Results.Conflict(new { error = "job_already_terminal", state = job.State.ToString() });

        var updated = await store.TryTransitionJobAsync(
            tenantId, id, jobId, job.TransitionVersion, DocumentJobState.Cancelled,
            leaseOwner: null, leaseExpiresAtUtc: null, resultId: job.ResultId, reasonCode: "cancelled_by_owner",
            updatedAtUtc: DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
        if (!updated)
            return Results.Conflict(new { error = "job_transition_conflict" });

        var refreshed = await store.GetJobAsync(tenantId, id, jobId, ct).ConfigureAwait(false);
        return Results.Ok(refreshed);
    }

    public static async Task<IResult> GetResultAsync(string id, string resultId, HttpContext context, CancellationToken ct)
    {
        if (!TryExtractAuthenticatedOwner(context.User, out var tenantId, out var principalId, out var applicationId))
            return Results.Unauthorized();

        var store = context.RequestServices.GetService<IDocumentServiceStore>();
        if (store is null)
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Document service is not configured.");

        var doc = await store.GetDocumentAsync(tenantId, id, ct).ConfigureAwait(false);
        if (doc is null)
            return Results.NotFound();
        if (doc.OwnerPrincipalId != principalId || !string.Equals(doc.ApplicationId, applicationId, StringComparison.Ordinal))
            return Results.Forbid();
        if (doc.State is DocumentLifecycleState.Deleting or DocumentLifecycleState.Deleted)
            return Results.StatusCode(StatusCodes.Status410Gone);

        var result = await store.GetResultAsync(tenantId, id, resultId, ct).ConfigureAwait(false);
        if (result is null)
            return Results.NotFound();
        if (result.OwnerPrincipalId != principalId || !string.Equals(result.ApplicationId, applicationId, StringComparison.Ordinal))
            return Results.Forbid();

        if (result.Visibility == DocumentResultVisibility.Blocked)
        {
            return Results.Json(new
            {
                resultId = result.ResultId,
                jobId = result.JobId,
                documentId = result.DocumentId,
                visibility = "blocked",
                reasonCode = "privacy_blocked"
            }, statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        return Results.Ok(result);
    }

    public static async Task<IResult> DownloadContentAsync(string id, HttpContext context, CancellationToken ct)
    {
        if (!TryExtractAuthenticatedOwner(context.User, out var tenantId, out var principalId, out var applicationId))
            return Results.Unauthorized();

        var store = context.RequestServices.GetService<IDocumentServiceStore>();
        var storage = context.RequestServices.GetService<IDocumentContentStorage>();
        if (store is null || storage is null)
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Document service is not configured.");

        var doc = await store.GetDocumentAsync(tenantId, id, ct).ConfigureAwait(false);
        if (doc is null)
            return Results.NotFound();
        if (doc.OwnerPrincipalId != principalId || !string.Equals(doc.ApplicationId, applicationId, StringComparison.Ordinal))
            return Results.Forbid();
        if (doc.State != DocumentLifecycleState.StoredAuthorized)
            return Results.Conflict(new { error = "document_not_available", state = doc.State.ToString() });

        var stream = await storage.OpenAuthorizedVersionAsync(tenantId, doc.StorageObjectId, doc.StorageVersionId, ct).ConfigureAwait(false);
        if (stream is null)
            return Results.NotFound();

        return Results.Stream(stream, doc.ContentType, doc.FileName);
    }

    public static async Task<IResult> DeleteDocumentAsync(string id, HttpContext context, CancellationToken ct)
    {
        if (!TryExtractAuthenticatedOwner(context.User, out var tenantId, out var principalId, out var applicationId))
            return Results.Unauthorized();

        var store = context.RequestServices.GetService<IDocumentServiceStore>();
        var storage = context.RequestServices.GetService<IDocumentContentStorage>();
        if (store is null || storage is null)
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Document service is not configured.");

        var doc = await store.GetDocumentAsync(tenantId, id, ct).ConfigureAwait(false);
        if (doc is null)
            return Results.NotFound();
        if (doc.OwnerPrincipalId != principalId || !string.Equals(doc.ApplicationId, applicationId, StringComparison.Ordinal))
            return Results.Forbid();
        if (doc.State == DocumentLifecycleState.Deleted)
            return Results.NoContent();

        var currentVersion = doc.TransitionVersion;
        if (doc.State != DocumentLifecycleState.Deleting)
        {
            var markedDeleting = await store.TryTransitionDocumentAsync(tenantId, id, currentVersion, DocumentLifecycleState.Deleting,
                null, null, "deleting", DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
            if (!markedDeleting)
                return Results.Conflict(new { error = "document_transition_conflict" });
            currentVersion += 1;
        }

        if (!string.IsNullOrWhiteSpace(doc.StorageObjectId) && !string.IsNullOrWhiteSpace(doc.StorageVersionId))
        {
            try
            {
                await storage.DeleteExactVersionAsync(tenantId, doc.StorageObjectId, doc.StorageVersionId, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "Document storage deletion failed; retry delete to complete.");
            }
        }

        var transitioned = await store.TryTransitionDocumentAsync(tenantId, id, currentVersion, DocumentLifecycleState.Deleted,
            null, null, "deleted_exact_version", DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
        if (!transitioned)
            return Results.Conflict(new { error = "document_transition_conflict" });
        return Results.NoContent();
    }

    internal static string? SniffSupportedDocumentMime(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 5 && data[0] == (byte)'%' && data[1] == (byte)'P' && data[2] == (byte)'D' && data[3] == (byte)'F' && data[4] == (byte)'-')
            return "application/pdf";
        if (data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
            data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A)
            return "image/png";
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            return "image/jpeg";
        if (data.Length >= 4 &&
            ((data[0] == (byte)'I' && data[1] == (byte)'I' && data[2] == 42 && data[3] == 0) ||
             (data[0] == (byte)'M' && data[1] == (byte)'M' && data[2] == 0 && data[3] == 42)))
            return "image/tiff";
        return null;
    }

    private static bool TryExtractAuthenticatedOwner(
        ClaimsPrincipal? user,
        out TenantId tenantId,
        out PrincipalId principalId,
        out string applicationId)
    {
        tenantId = default;
        principalId = default;
        applicationId = string.Empty;

        if (user?.Identity?.IsAuthenticated != true)
            return false;

        var rawTenant = user.FindFirstValue("tenant_id") ?? user.FindFirstValue("tid");
        var rawPrincipal = user.FindFirstValue("principal_id") ?? user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub");
        var applicationClaims = user.FindAll("application_id").Concat(user.FindAll("app_id"))
            .Concat(user.FindAll("azp")).Select(claim => claim.Value).ToArray();
        var rawApp = applicationClaims.FirstOrDefault();

        if (string.IsNullOrWhiteSpace(rawTenant) || string.IsNullOrWhiteSpace(rawPrincipal) || string.IsNullOrWhiteSpace(rawApp))
            return false;
        if (applicationClaims.Any(value => !string.Equals(value, rawApp, StringComparison.Ordinal)))
            return false;

        try
        {
            tenantId = new TenantId(Ulid.Parse(rawTenant));
            principalId = new PrincipalId(Ulid.Parse(rawPrincipal));
        }
        catch (FormatException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }

        applicationId = rawApp;
        return true;
    }
}
