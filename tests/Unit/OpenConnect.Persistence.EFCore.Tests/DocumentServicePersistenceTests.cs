using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Documents;
using OpenConnect.Persistence.EFCore.Documents;
using Xunit;

namespace OpenConnect.Persistence.EFCore.Tests;

public sealed class DocumentServicePersistenceTests
{
    private sealed class TestDocumentDbContext(DbContextOptions<TestDocumentDbContext> options) : DbContext(options)
    {
        public DbSet<DocumentEntity> Documents => Set<DocumentEntity>();
        public DbSet<DocumentJobEntity> DocumentJobs => Set<DocumentJobEntity>();
        public DbSet<DocumentResultEntity> DocumentResults => Set<DocumentResultEntity>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureOpenConnectDocuments();
        }
    }

    [Fact]
    public async Task EfDocumentServiceStore_enforces_lifecycle_cas_idempotency_fingerprint_and_tenant_isolation()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TestDocumentDbContext>()
            .UseSqlite(connection)
            .Options;

        await using (var setup = new TestDocumentDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        var tenantA = new TenantId(Ulid.NewUlid());
        var tenantB = new TenantId(Ulid.NewUlid());
        var principal1 = new PrincipalId(Ulid.NewUlid());
        var docId = Ulid.NewUlid().ToString();
        var now = DateTimeOffset.UtcNow;

        await using var db = new TestDocumentDbContext(options);
        var store = new EfDocumentServiceStore<TestDocumentDbContext>(db);

        var staging = new DocumentRecord(
            docId, tenantA, "app-1", principal1, "invoice.pdf", "application/pdf", 1024,
            new string('a', 64), string.Empty, string.Empty, DocumentLifecycleState.Staging, 1, "staging", now, now);
        await store.CreateDocumentAsync(staging);

        // Wrong transition version fails CAS
        Assert.False(await store.TryTransitionDocumentAsync(tenantA, docId, expectedTransitionVersion: 99,
            DocumentLifecycleState.StoredAuthorized, "obj-1", "ver-1", "stored", now.AddSeconds(1)));

        // Valid transition succeeds and increments TransitionVersion
        Assert.True(await store.TryTransitionDocumentAsync(tenantA, docId, expectedTransitionVersion: 1,
            DocumentLifecycleState.StoredAuthorized, "obj-1", "ver-1", "stored_authorized", now.AddSeconds(1)));

        var stored = await store.GetDocumentAsync(tenantA, docId);
        Assert.NotNull(stored);
        Assert.Equal(DocumentLifecycleState.StoredAuthorized, stored.State);
        Assert.Equal(2, stored.TransitionVersion);
        Assert.Equal("obj-1", stored.StorageObjectId);
        Assert.Equal("ver-1", stored.StorageVersionId);

        // Cross-tenant read returns null
        Assert.Null(await store.GetDocumentAsync(tenantB, docId));

        // Idempotent job submission + identical retry + conflicting fingerprint
        var job1 = new DocumentJobRecord(
            Ulid.NewUlid().ToString(), docId, tenantA, "app-1", principal1, "documents.analyze",
            "idem-key-1", new string('b', 64), DocumentJobState.Accepted, 1, 0, null, null, null, "accepted", now, now)
        {
            MaxPages = 7,
            SchemaJson = "{\"type\":\"object\"}"
        };
        var first = await store.SubmitJobAsync(job1);
        Assert.False(first.Deduplicated);
        Assert.False(first.FingerprintConflict);

        var storedJob = await store.GetJobAsync(tenantA, docId, job1.JobId);
        Assert.NotNull(storedJob);
        Assert.Equal(7, storedJob.MaxPages);
        Assert.Equal("{\"type\":\"object\"}", storedJob.SchemaJson);

        var retry = await store.SubmitJobAsync(job1 with { JobId = Ulid.NewUlid().ToString() });
        Assert.True(retry.Deduplicated);
        Assert.False(retry.FingerprintConflict);
        Assert.Equal(first.Job.JobId, retry.Job.JobId);
        Assert.Equal(7, retry.Job.MaxPages);
        Assert.Equal("{\"type\":\"object\"}", retry.Job.SchemaJson);

        var conflict = await store.SubmitJobAsync(job1 with { JobId = Ulid.NewUlid().ToString(), RequestFingerprint = new string('c', 64) });
        Assert.False(conflict.Deduplicated);
        Assert.True(conflict.FingerprintConflict);

        // Transition job to Claimed -> Succeeded and save cited result
        Assert.True(await store.TryTransitionJobAsync(tenantA, docId, first.Job.JobId, 1,
            DocumentJobState.Claimed, "worker-1", now.AddMinutes(1), null, "claimed", now.AddSeconds(2)));
        var resultId = Ulid.NewUlid().ToString();
        var resultRecord = new DocumentResultRecord(
            resultId, first.Job.JobId, docId, tenantA, "app-1", principal1,
            DocumentResultVisibility.Redacted, "{\"total\":\"[OC_MASKED]\"}",
            [new DocumentSourceCitation("total", 0, 12, 24)],
            new string('d', 64), now.AddSeconds(3));
        await store.SaveResultAsync(resultRecord);
        Assert.True(await store.TryTransitionJobAsync(tenantA, docId, first.Job.JobId, 2,
            DocumentJobState.Succeeded, null, null, resultId, "succeeded", now.AddSeconds(3)));

        var loadedResult = await store.GetResultAsync(tenantA, docId, resultId);
        Assert.NotNull(loadedResult);
        Assert.Equal(DocumentResultVisibility.Redacted, loadedResult.Visibility);
        var citation = Assert.Single(loadedResult.Citations);
        Assert.Equal("total", citation.FieldName);
        Assert.Null(await store.GetResultAsync(tenantB, docId, resultId));
    }

    [Fact]
    public async Task EfDocumentServiceStore_enforces_state_machines_and_cleans_up_jobs_and_results_on_delete()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<TestDocumentDbContext>()
            .UseSqlite(connection)
            .Options;

        await using (var setup = new TestDocumentDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
        }

        var tenantA = new TenantId(Ulid.NewUlid());
        var principal1 = new PrincipalId(Ulid.NewUlid());
        var docId = Ulid.NewUlid().ToString();
        var now = DateTimeOffset.UtcNow;

        await using var db = new TestDocumentDbContext(options);
        var store = new EfDocumentServiceStore<TestDocumentDbContext>(db);

        await store.CreateDocumentAsync(new DocumentRecord(
            docId, tenantA, "app-1", principal1, "report.pdf", "application/pdf", 512,
            new string('a', 64), string.Empty, string.Empty, DocumentLifecycleState.Staging, 1, "staging", now, now));
        Assert.True(await store.TryTransitionDocumentAsync(tenantA, docId, 1,
            DocumentLifecycleState.StoredAuthorized, "obj-1", "ver-1", "stored_authorized", now.AddSeconds(1)));

        // Submit two jobs: one finishes (Succeeded), one stays active (Claimed).
        var doneJob = new DocumentJobRecord(
            Ulid.NewUlid().ToString(), docId, tenantA, "app-1", principal1, "documents.ocr",
            "idem-done", new string('b', 64), DocumentJobState.Accepted, 1, 0, null, null, null, "accepted", now, now);
        var activeJob = new DocumentJobRecord(
            Ulid.NewUlid().ToString(), docId, tenantA, "app-1", principal1, "documents.analyze",
            "idem-active", new string('c', 64), DocumentJobState.Accepted, 1, 0, null, null, null, "accepted", now, now);
        await store.SubmitJobAsync(doneJob);
        await store.SubmitJobAsync(activeJob);

        Assert.True(await store.TryTransitionJobAsync(tenantA, docId, doneJob.JobId, 1,
            DocumentJobState.Succeeded, null, null, "res-1", "succeeded", now.AddSeconds(2)));
        Assert.True(await store.TryTransitionJobAsync(tenantA, docId, activeJob.JobId, 1,
            DocumentJobState.Claimed, "worker-1", now.AddMinutes(1), null, "claimed", now.AddSeconds(2)));

        // Illegal job transitions out of terminal states or backward transitions return false.
        Assert.False(await store.TryTransitionJobAsync(tenantA, docId, doneJob.JobId, 2,
            DocumentJobState.Processing, "worker-2", now.AddMinutes(2), null, "retry", now.AddSeconds(3)));
        Assert.False(await store.TryTransitionJobAsync(tenantA, docId, doneJob.JobId, 2,
            DocumentJobState.Cancelled, null, null, null, "cancel", now.AddSeconds(3)));
        Assert.False(await store.TryTransitionJobAsync(tenantA, docId, activeJob.JobId, 2,
            DocumentJobState.Accepted, null, null, null, "rewind", now.AddSeconds(3)));

        var resultId = Ulid.NewUlid().ToString();
        await store.SaveResultAsync(new DocumentResultRecord(
            resultId, doneJob.JobId, docId, tenantA, "app-1", principal1,
            DocumentResultVisibility.Redacted, "{\"name\":\"Alice\"}",
            [new DocumentSourceCitation("name", 0, 0, 5)], new string('d', 64), now.AddSeconds(2)));

        // Transition document to Deleting -> cancels active job, preserves Succeeded job, purges results.
        Assert.True(await store.TryTransitionDocumentAsync(tenantA, docId, 2,
            DocumentLifecycleState.Deleting, null, null, "deleting", now.AddSeconds(4)));

        var cancelledJob = await store.GetJobAsync(tenantA, docId, activeJob.JobId);
        Assert.NotNull(cancelledJob);
        Assert.Equal(DocumentJobState.Cancelled, cancelledJob.State);
        Assert.Equal("document_deleted", cancelledJob.ReasonCode);
        Assert.Null(cancelledJob.LeaseOwner);

        var completedJob = await store.GetJobAsync(tenantA, docId, doneJob.JobId);
        Assert.NotNull(completedJob);
        Assert.Equal(DocumentJobState.Succeeded, completedJob.State);

        Assert.Null(await store.GetResultAsync(tenantA, docId, resultId));

        // Submitting a new job against a Deleting document fails with DocumentUnavailable and does not insert a job.
        var lateJob = new DocumentJobRecord(
            Ulid.NewUlid().ToString(), docId, tenantA, "app-1", principal1, "documents.ocr",
            "idem-late", new string('e', 64), DocumentJobState.Accepted, 1, 0, null, null, null, "accepted", now.AddSeconds(5), now.AddSeconds(5));
        var lateOutcome = await store.SubmitJobAsync(lateJob);
        Assert.True(lateOutcome.DocumentUnavailable);
        Assert.Null(await store.GetJobAsync(tenantA, docId, lateJob.JobId));

        // Finalize Deleting -> Deleted.
        Assert.True(await store.TryTransitionDocumentAsync(tenantA, docId, 3,
            DocumentLifecycleState.Deleted, null, null, "deleted_exact_version", now.AddSeconds(6)));

        // Illegal document transitions out of Deleted return false.
        Assert.False(await store.TryTransitionDocumentAsync(tenantA, docId, 4,
            DocumentLifecycleState.StoredAuthorized, "obj-1", "ver-1", "resurrect", now.AddSeconds(7)));
        Assert.False(await store.TryTransitionDocumentAsync(tenantA, docId, 4,
            DocumentLifecycleState.Deleting, null, null, "redelete", now.AddSeconds(7)));
    }
}
