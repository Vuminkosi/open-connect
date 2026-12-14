using System.Net;
using System.Security.Cryptography;
using Minio;
using Xunit;

namespace OpenConnect.Storage.Minio.Tests;

public sealed class MinioDocumentWriterSdkTests
{
    [Fact]
    public async Task PreparedUploadCanBeRecoveredWithoutAnotherWrite()
    {
        using var handler = new S3Handler();
        using var http = new HttpClient(handler);
        using var client = new MinioClient().WithEndpoint("localhost:9000")
            .WithCredentials("fixture-access", "fixture-secret").WithRegion("us-east-1").WithHttpClient(http).Build();
        var storage = new MinioEncryptedAttachmentStore(client, "private-bucket");
        const string tenant = "01ARZ3NDEKTSV4RRFFQ69G5FAV";
        const string attachment = "01ARZ3NDEKTSV4RRFFQ69G5FAW";
        var app = Guid.NewGuid().ToString("D");
        var data = new byte[] { 1, 2, 3 };
        var digest = Convert.ToHexString(SHA256.HashData(data));
        var key = MinioEncryptedAttachmentStore.CreateObjectKey(tenant, app, attachment);
        var saved = await storage.WritePreparedAsync(tenant, app, attachment, key, data, digest);
        var recovered = await storage.RecoverAsync(tenant, app, attachment, key, digest, data.Length);
        Assert.Equal(saved, recovered);
        Assert.Single(handler.Requests, request => request.StartsWith("PUT ", StringComparison.Ordinal));
        await Assert.ThrowsAsync<InvalidOperationException>(() => storage.RecoverAsync(tenant, app, attachment, key, new string('0', 64), data.Length));
        await Assert.ThrowsAsync<ArgumentException>(() => storage.RecoverAsync(tenant, Guid.NewGuid().ToString("D"), attachment, key, digest, data.Length));
    }

    [Fact]
    public async Task RecoveryFailsClosedWhenStorageDeniesAccess()
    {
        using var handler = new S3Handler { DenyHead = true };
        using var http = new HttpClient(handler);
        using var client = new MinioClient().WithEndpoint("localhost:9000")
            .WithCredentials("fixture-access", "fixture-secret").WithRegion("us-east-1").WithHttpClient(http).Build();
        var storage = new MinioEncryptedAttachmentStore(client, "private-bucket");
        const string tenant = "01ARZ3NDEKTSV4RRFFQ69G5FAV";
        const string attachment = "01ARZ3NDEKTSV4RRFFQ69G5FAW";
        var app = Guid.NewGuid().ToString("D");
        var key = MinioEncryptedAttachmentStore.CreateObjectKey(tenant, app, attachment);
        await Assert.ThrowsAsync<InvalidOperationException>(() => storage.RecoverAsync(tenant, app, attachment, key, new string('0', 64), 3));
        Assert.DoesNotContain(handler.Requests, request => request.StartsWith("PUT ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RecoveryReturnsNullForMissingObject()
    {
        using var handler = new S3Handler { MissingHead = true };
        using var http = new HttpClient(handler);
        using var client = new MinioClient().WithEndpoint("localhost:9000")
            .WithCredentials("fixture-access", "fixture-secret").WithRegion("us-east-1").WithHttpClient(http).Build();
        var storage = new MinioEncryptedAttachmentStore(client, "private-bucket");
        const string tenant = "01ARZ3NDEKTSV4RRFFQ69G5FAV";
        const string attachment = "01ARZ3NDEKTSV4RRFFQ69G5FAW";
        var app = Guid.NewGuid().ToString("D");
        var key = MinioEncryptedAttachmentStore.CreateObjectKey(tenant, app, attachment);
        Assert.Null(await storage.RecoverAsync(tenant, app, attachment, key, new string('0', 64), 3));
    }

    [Fact]
    public async Task EncryptedAttachmentUsesScopedUniqueObjectAndVerifiesExactVersion()
    {
        using var handler = new S3Handler();
        using var http = new HttpClient(handler);
        using var client = new MinioClient().WithEndpoint("localhost:9000")
            .WithCredentials("fixture-access", "fixture-secret").WithRegion("us-east-1").WithHttpClient(http).Build();
        var storage = new MinioEncryptedAttachmentStore(client, "private-bucket");
        const string tenant = "01ARZ3NDEKTSV4RRFFQ69G5FAV";
        const string attachment = "01ARZ3NDEKTSV4RRFFQ69G5FAW";
        var app = Guid.NewGuid().ToString("D");
        var data = new byte[] { 1, 2, 3 };
        var digest = Convert.ToHexString(SHA256.HashData(data));
        var saved = await storage.WriteAsync(tenant, app, attachment, data, digest);
        Assert.Equal("version-1", saved.VersionId);
        Assert.Equal(data, await storage.ReadAsync(tenant, app, attachment, saved.ObjectKey, saved.VersionId, digest, data.Length));
        await Assert.ThrowsAsync<ArgumentException>(() => storage.ReadAsync(tenant, Guid.NewGuid().ToString("D"), attachment, saved.ObjectKey, saved.VersionId, digest, data.Length));
        await Assert.ThrowsAsync<ArgumentException>(() => storage.WriteAsync(tenant, app, attachment, data, new string('0', 64)));
        var next = await storage.WriteAsync(tenant, app, attachment, data, digest);
        Assert.NotEqual(saved.ObjectKey, next.ObjectKey);
    }

    [Fact]
    public async Task EncryptedAttachmentRejectsTamperedStorageReadback()
    {
        using var handler = new S3Handler { TamperRead = true };
        using var http = new HttpClient(handler);
        using var client = new MinioClient().WithEndpoint("localhost:9000")
            .WithCredentials("fixture-access", "fixture-secret").WithRegion("us-east-1").WithHttpClient(http).Build();
        var storage = new MinioEncryptedAttachmentStore(client, "private-bucket");
        var data = new byte[] { 1, 2, 3 };
        await Assert.ThrowsAsync<InvalidOperationException>(() => storage.WriteAsync("01ARZ3NDEKTSV4RRFFQ69G5FAV", Guid.NewGuid().ToString("D"),
            "01ARZ3NDEKTSV4RRFFQ69G5FAW", data, Convert.ToHexString(SHA256.HashData(data))));
    }

    [Fact]
    public async Task UsesSdkToWriteAndReadBackAnExactVersion()
    {
        using var handler = new S3Handler();
        using var http = new HttpClient(handler);
        using var client = new MinioClient().WithEndpoint("localhost:9000")
            .WithCredentials("fixture-access", "fixture-secret").WithRegion("us-east-1").WithHttpClient(http).Build();
        var writer = new MinioDocumentWriter(client, "private-bucket", (_, _) => Task.CompletedTask,
            (_, _) => ValueTask.FromResult(true));

        var result = await writer.StoreAsync("01ARZ3NDEKTSV4RRFFQ69G5FAV", new byte[] { 1, 2, 3 });

        Assert.Equal("version-1", result.VersionId);
        Assert.Equal(new byte[] { 1, 2, 3 }, handler.Stored);
        Assert.Contains(handler.Requests, request => request.Contains("versionId=version-1", StringComparison.Ordinal));
        Assert.DoesNotContain(handler.Requests, request => request.StartsWith("DELETE ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SuspendedVersioningPreventsUpload()
    {
        using var handler = new S3Handler { Versioning = "Suspended" };
        using var http = new HttpClient(handler);
        using var client = new MinioClient().WithEndpoint("localhost:9000")
            .WithCredentials("fixture-access", "fixture-secret").WithRegion("us-east-1").WithHttpClient(http).Build();
        var writer = new MinioDocumentWriter(client, "private-bucket", (_, _) => Task.CompletedTask,
            (_, _) => ValueTask.FromResult(true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.StoreAsync("01ARZ3NDEKTSV4RRFFQ69G5FAV", new byte[] { 1 }));
        Assert.Null(handler.Stored);
        Assert.DoesNotContain(handler.Requests, request => request.StartsWith("PUT ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ChangedReadbackDoesNotReturnAReferenceAndDeletesOrphanVersion()
    {
        using var handler = new S3Handler { TamperRead = true };
        using var http = new HttpClient(handler);
        using var client = new MinioClient().WithEndpoint("localhost:9000")
            .WithCredentials("fixture-access", "fixture-secret").WithRegion("us-east-1").WithHttpClient(http).Build();
        var writer = new MinioDocumentWriter(client, "private-bucket", (_, _) => Task.CompletedTask,
            (_, _) => ValueTask.FromResult(true));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => writer.StoreAsync("01ARZ3NDEKTSV4RRFFQ69G5FAV", new byte[] { 1, 2, 3 }));
        Assert.Equal("Document storage is unavailable.", ex.Message);
        Assert.Contains(handler.Requests, request => request.StartsWith("DELETE ", StringComparison.Ordinal) && request.Contains("versionId=version-1", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, false)] // Stat size mismatch
    [InlineData(false, true)] // Readback failure
    public async Task PostUploadFailuresTriggerOrphanVersionDeletion(bool mismatchSize, bool failRead)
    {
        using var handler = new S3Handler
        {
            MismatchHeadSize = mismatchSize,
            FailGet = failRead
        };
        using var http = new HttpClient(handler);
        using var client = new MinioClient().WithEndpoint("localhost:9000")
            .WithCredentials("fixture-access", "fixture-secret").WithRegion("us-east-1").WithHttpClient(http).Build();
        var writer = new MinioDocumentWriter(client, "private-bucket", (_, _) => Task.CompletedTask,
            (_, _) => ValueTask.FromResult(true));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => writer.StoreAsync("01ARZ3NDEKTSV4RRFFQ69G5FAV", new byte[] { 1, 2, 3 }));
        Assert.Equal("Document storage is unavailable.", ex.Message);
        Assert.DoesNotContain("private-bucket", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("01ARZ3NDEKTSV4RRFFQ69G5FAV", ex.Message, StringComparison.Ordinal);
        Assert.Contains(handler.Requests, request => request.StartsWith("DELETE ", StringComparison.Ordinal) && request.Contains("versionId=version-1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CancellationAfterUploadDeletesOrphanVersionWithFreshToken()
    {
        using var cts = new CancellationTokenSource();
        var deletedWithUncancelledToken = false;
        string? deletedVersion = null;
        var writer = new MinioDocumentWriter(
            authorize: (_, _) => ValueTask.FromResult(true),
            scan: (_, _) => Task.CompletedTask,
            write: (_, _, _) =>
            {
                cts.Cancel();
                return Task.FromResult("version-cancel-1");
            },
            read: (_, _, _) => throw new InvalidOperationException("should not reach read"),
            deleteVersion: (_, version, cleanupToken) =>
            {
                deletedVersion = version;
                deletedWithUncancelledToken = !cleanupToken.IsCancellationRequested;
                return Task.CompletedTask;
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            writer.StoreAsync("01ARZ3NDEKTSV4RRFFQ69G5FAV", new byte[] { 1, 2, 3 }, cts.Token));
        Assert.Equal("version-cancel-1", deletedVersion);
        Assert.True(deletedWithUncancelledToken);
    }

    [Fact]
    public async Task CleanupFailureDoesNotMaskOriginalError()
    {
        using var handler = new S3Handler { TamperRead = true, FailDelete = true };
        using var http = new HttpClient(handler);
        using var client = new MinioClient().WithEndpoint("localhost:9000")
            .WithCredentials("fixture-access", "fixture-secret").WithRegion("us-east-1").WithHttpClient(http).Build();
        var writer = new MinioDocumentWriter(client, "private-bucket", (_, _) => Task.CompletedTask,
            (_, _) => ValueTask.FromResult(true));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => writer.StoreAsync("01ARZ3NDEKTSV4RRFFQ69G5FAV", new byte[] { 1, 2, 3 }));
        Assert.Equal("Document storage is unavailable.", ex.Message);
        Assert.Contains(handler.Requests, request => request.StartsWith("DELETE ", StringComparison.Ordinal) && request.Contains("versionId=version-1", StringComparison.Ordinal));
    }

    private sealed class S3Handler : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public byte[]? Stored { get; private set; }
        public string Versioning { get; init; } = "Enabled";
        public bool TamperRead { get; init; }
        public bool DenyHead { get; init; }
        public bool MissingHead { get; init; }
        public bool MismatchHeadSize { get; init; }
        public bool MismatchHeadEtag { get; init; }
        public bool FailGet { get; init; }
        public bool FailDelete { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Add($"{request.Method} {uri.PathAndQuery}");
            if (request.Method == HttpMethod.Delete)
            {
                if (FailDelete)
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError);
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }
            if (DenyHead && request.Method == HttpMethod.Head)
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            if (MissingHead && request.Method == HttpMethod.Head && uri.AbsolutePath.Trim('/') == "private-bucket")
                return new HttpResponseMessage(HttpStatusCode.OK);
            if (MissingHead && request.Method == HttpMethod.Head)
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (uri.Query.Contains("versioning", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($"<VersioningConfiguration xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\"><Status>{Versioning}</Status></VersioningConfiguration>") };
            if (request.Method == HttpMethod.Put)
            {
                Stored = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                var putResp = new HttpResponseMessage(HttpStatusCode.OK) { Headers = { ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"etag\"") } };
                putResp.Headers.TryAddWithoutValidation("x-amz-version-id", "version-1");
                return putResp;
            }
            if (request.Method == HttpMethod.Get && FailGet)
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);
            if (request.Method == HttpMethod.Head || request.Method == HttpMethod.Get)
            {
                var body = TamperRead && request.Method == HttpMethod.Get ? Stored!.Select(value => (byte)(value ^ 1)).ToArray() : Stored!;
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
                response.Content.Headers.ContentLength = MismatchHeadSize && request.Method == HttpMethod.Head ? Stored!.Length + 1 : Stored!.Length;
                response.Headers.TryAddWithoutValidation("x-amz-version-id", "version-1");
                response.Headers.TryAddWithoutValidation("ETag", MismatchHeadEtag && request.Method == HttpMethod.Head ? "\"other-etag\"" : "\"etag\"");
                response.Content.Headers.LastModified = DateTimeOffset.UtcNow;
                return response;
            }
            throw new InvalidOperationException("Unexpected S3 request.");
        }
    }
}
