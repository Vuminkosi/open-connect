using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Minio;
using Minio.DataModel.Args;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Docs.AssistantHost.Identity;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.Messaging;
using OpenConnect.Privacy;
using OpenConnect.Storage.Minio;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class ProductionAttachmentCommitterTests
{
    [PostgresMinioFact]
    public async Task ConcurrentCommitsReturnOneImmutableObjectVersion()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN")!;
        var endpoint = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_MINIO_ENDPOINT")!;
        using var client = new MinioClient().WithEndpoint(endpoint)
            .WithCredentials(Environment.GetEnvironmentVariable("OPENCONNECT_TEST_MINIO_ACCESS")!, Environment.GetEnvironmentVariable("OPENCONNECT_TEST_MINIO_SECRET")!)
            .WithRegion("us-east-1").Build();
        var bucket = "oc-commit-" + Guid.NewGuid().ToString("N");
        await client.MakeBucketAsync(new MakeBucketArgs().WithBucket(bucket));
        await client.SetVersioningAsync(new SetVersioningArgs().WithBucket(bucket).WithVersioningEnabled());
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection,
            npgsql => npgsql.MigrationsAssembly(typeof(ProductionHostRegistration).Assembly.FullName)).Options;
        var cloud = Guid.NewGuid();
        var tenant = CloudTenantIdentity.ToHostTenantId(cloud);
        var app = Guid.NewGuid().ToString("D");
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        var conversation = new ConversationId(Ulid.NewUlid());
        var now = DateTimeOffset.UtcNow;
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tenant_id", tenant.Value.ToString()), new Claim("cloud_tenant_id", cloud.ToString("D")),
            new Claim("application_id", app), new Claim(ClaimTypes.NameIdentifier, principal.Value.ToString()),
            new Claim("device_id", device.Value.ToString()), new Claim("scope", "messaging.device")], ProductionAuthenticationHandler.SchemeName))
        };
        var accessor = new HttpContextAccessor { HttpContext = context };
        var data = RandomNumberGenerator.GetBytes(1024);
        var digest = Convert.ToHexString(SHA256.HashData(data));
        AttachmentRecord reservation;
        await using (var setup = new OpenConnectDbContext(options))
        {
            await setup.Database.MigrateAsync();
            await new EfDeviceEnrollmentStore<OpenConnectDbContext>(setup).UpsertDeviceAsync(new DeviceRecord(tenant, app, principal, device,
                DevicePlatform.Android, "phone", "key", "fingerprint", DeviceStatus.Verified, now, now));
            var member = new ConversationParticipant(conversation, ParticipantKind.Human, principal, null, ParticipantRole.Owner, ParticipantStatus.Active, 1, JoinedAt: now);
            await new EfMessagingConversationStore<OpenConnectDbContext>(setup).CreateConversationAsync(new ConversationRecord(tenant, app, conversation,
                ConversationSecurityProfile.PrivateE2EE, ConversationState.Active, 1, 1, 1, now, [member]));
            reservation = await new ProductionAttachmentInitializer(setup, accessor, TimeProvider.System)
                .InitializeAsync(tenant, conversation, data.Length, digest, TimeSpan.FromMinutes(15), default);
        }
        var storage = new MinioEncryptedAttachmentStore(client, bucket);
        using var s3 = new AmazonS3Client(Environment.GetEnvironmentVariable("OPENCONNECT_TEST_MINIO_ACCESS")!,
            Environment.GetEnvironmentVariable("OPENCONNECT_TEST_MINIO_SECRET")!, S3Config("http://" + endpoint));
        var conditional = new ConditionalAttachmentWriter(s3, bucket, storage);
        async Task<AttachmentRecord> CommitAsync()
        {
            await using var db = new OpenConnectDbContext(options);
            return await new ProductionAttachmentStore(db, accessor, storage, conditional, TimeProvider.System)
                .CompleteUploadAsync(tenant, reservation.AttachmentId, data);
        }
        var results = await Task.WhenAll(CommitAsync(), CommitAsync());
        Assert.All(results, result => Assert.Equal(AttachmentState.Committed, result.State));
        Assert.Equal(results[0].ObjectVersion, results[1].ObjectVersion);
        Assert.Equal(data, await storage.ReadAsync(tenant.Value.ToString(), app, reservation.AttachmentId.Value.ToString(),
            reservation.ObjectKey, results[0].ObjectVersion, digest, data.Length));
        await using (var db = new OpenConnectDbContext(options))
        {
            var store = new ProductionAttachmentStore(db, accessor, storage, conditional, TimeProvider.System);
            Assert.Equal(data, (await store.DownloadAsync(tenant, reservation.AttachmentId))!.EncryptedBytes.ToArray());
            var identity = (ClaimsIdentity)context.User.Identity!;
            identity.RemoveClaim(identity.FindFirst("application_id")!);
            identity.AddClaim(new Claim("application_id", Guid.NewGuid().ToString("D")));
            Assert.Null(await store.DownloadAsync(tenant, reservation.AttachmentId));
            identity.RemoveClaim(identity.FindFirst("application_id")!);
            identity.AddClaim(new Claim("application_id", app));
        }
        await using (var db = new OpenConnectDbContext(options))
        {
            var row = await db.MessagingDevices.SingleAsync(item => item.TenantId == tenant.Value.ToString() && item.ApplicationId == app);
            row.Status = nameof(DeviceStatus.Revoked);
            await db.SaveChangesAsync();
            var store = new ProductionAttachmentStore(db, accessor, storage, conditional, TimeProvider.System);
            Assert.Null(await store.DownloadAsync(tenant, reservation.AttachmentId));
        }
        var secondKey = MinioEncryptedAttachmentStore.CreateObjectKey(tenant.Value.ToString(), app, reservation.AttachmentId.Value.ToString());
        var conditionalResults = await Task.WhenAll(
            conditional.WriteAsync(tenant.Value.ToString(), app, reservation.AttachmentId.Value.ToString(), secondKey, data, digest, default),
            conditional.WriteAsync(tenant.Value.ToString(), app, reservation.AttachmentId.Value.ToString(), secondKey, data, digest, default));
        Assert.Equal(conditionalResults[0], conditionalResults[1]);
        await client.RemoveObjectAsync(new RemoveObjectArgs().WithBucket(bucket).WithObject(secondKey).WithVersionId(conditionalResults[0].VersionId));
        await client.RemoveObjectAsync(new RemoveObjectArgs().WithBucket(bucket).WithObject(reservation.ObjectKey).WithVersionId(results[0].ObjectVersion));
        await client.RemoveBucketAsync(new RemoveBucketArgs().WithBucket(bucket));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommitsOrRecoversObjectWithoutReuploadAndRejectsDifferentPayload(bool alreadyUploaded)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseSqlite(connection).Options;
        var cloud = Guid.NewGuid();
        var tenant = CloudTenantIdentity.ToHostTenantId(cloud);
        var app = Guid.NewGuid().ToString("D");
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        var conversation = new ConversationId(Ulid.NewUlid());
        var now = DateTimeOffset.UtcNow;
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tenant_id", tenant.Value.ToString()), new Claim("cloud_tenant_id", cloud.ToString("D")),
            new Claim("application_id", app), new Claim(ClaimTypes.NameIdentifier, principal.Value.ToString()),
            new Claim("device_id", device.Value.ToString()), new Claim("scope", "messaging.device")], ProductionAuthenticationHandler.SchemeName))
        };
        var accessor = new HttpContextAccessor { HttpContext = context };
        var data = new byte[] { 1, 2, 3 };
        var digest = Convert.ToHexString(SHA256.HashData(data));
        AttachmentRecord reservation;
        await using (var setup = new OpenConnectDbContext(options))
        {
            await setup.Database.EnsureCreatedAsync();
            await new EfDeviceEnrollmentStore<OpenConnectDbContext>(setup).UpsertDeviceAsync(new DeviceRecord(tenant, app, principal, device,
                DevicePlatform.Android, "phone", "key", "fingerprint", DeviceStatus.Verified, now, now));
            var member = new ConversationParticipant(conversation, ParticipantKind.Human, principal, null, ParticipantRole.Owner, ParticipantStatus.Active, 1, JoinedAt: now);
            await new EfMessagingConversationStore<OpenConnectDbContext>(setup).CreateConversationAsync(new ConversationRecord(tenant, app, conversation,
                ConversationSecurityProfile.PrivateE2EE, ConversationState.Active, 1, 1, 1, now, [member]));
            reservation = await new ProductionAttachmentInitializer(setup, accessor, TimeProvider.System)
                .InitializeAsync(tenant, conversation, data.Length, digest, TimeSpan.FromMinutes(15), default);
        }
        using var handler = new S3Handler();
        using var http = new HttpClient(handler);
        using var client = new MinioClient().WithEndpoint("localhost:9000").WithCredentials("test-access", "test-secret")
            .WithRegion("us-east-1").WithHttpClient(http).Build();
        var storage = new MinioEncryptedAttachmentStore(client, "private-bucket");
        var config = S3Config("http://localhost:9000");
        config.HttpClientFactory = new TestHttpFactory(handler);
        using var s3 = new AmazonS3Client("test-access", "test-secret", config);
        var conditional = new ConditionalAttachmentWriter(s3, "private-bucket", storage);
        if (alreadyUploaded)
            await storage.WritePreparedAsync(tenant.Value.ToString(), app, reservation.AttachmentId.Value.ToString(), reservation.ObjectKey, data, digest);
        await using (var db = new OpenConnectDbContext(options))
        {
            var committer = new ProductionAttachmentCommitter(db, accessor, storage, conditional, TimeProvider.System);
            var result = await committer.CommitAsync(tenant, reservation.AttachmentId, data, default);
            Assert.Equal(AttachmentState.Committed, result.State);
            Assert.Equal("version-1", result.ObjectVersion);
        }
        await using (var db = new OpenConnectDbContext(options))
        {
            var committer = new ProductionAttachmentCommitter(db, accessor, storage, conditional, TimeProvider.System);
            Assert.Equal(AttachmentState.Committed, (await committer.CommitAsync(tenant, reservation.AttachmentId, data, default)).State);
            await Assert.ThrowsAsync<MessagingDomainException>(() => committer.CommitAsync(tenant, reservation.AttachmentId, new byte[] { 3, 2, 1 }, default));
        }
        Assert.Equal(1, handler.Uploads);
        Assert.Equal(!alreadyUploaded, handler.SawConditionalWrite);
    }

    private static AmazonS3Config S3Config(string endpoint) => new()
    {
        ServiceURL = endpoint,
        ForcePathStyle = true,
        AuthenticationRegion = "us-east-1",
        MaxErrorRetry = 0,
        RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED
    };

    private sealed class TestHttpFactory(HttpMessageHandler handler) : Amazon.Runtime.HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => new(handler, disposeHandler: false);
    }

    private sealed class S3Handler : HttpMessageHandler
    {
        private byte[]? _stored;
        internal int Uploads { get; private set; }
        internal bool SawConditionalWrite { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Query.Contains("versioning", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<VersioningConfiguration xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\"><Status>Enabled</Status></VersioningConfiguration>") };
            if (request.Method == HttpMethod.Put)
            {
                Uploads++;
                SawConditionalWrite = request.Headers.IfNoneMatch.Any(tag => tag.Tag == "*");
                _stored = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Headers = { ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"etag\"") } };
                response.Headers.TryAddWithoutValidation("x-amz-version-id", "version-1");
                return response;
            }
            if (request.Method == HttpMethod.Head || request.Method == HttpMethod.Get)
            {
                if (_stored is null && request.RequestUri.AbsolutePath.Trim('/') == "private-bucket")
                    return new HttpResponseMessage(HttpStatusCode.OK);
                if (_stored is null)
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_stored!) };
                response.Content.Headers.ContentLength = _stored!.Length;
                response.Headers.TryAddWithoutValidation("x-amz-version-id", "version-1");
                response.Headers.TryAddWithoutValidation("ETag", "\"etag\"");
                response.Content.Headers.LastModified = DateTimeOffset.UtcNow;
                return response;
            }
            throw new InvalidOperationException("Unexpected storage request.");
        }
    }
}

public sealed class PostgresMinioFactAttribute : FactAttribute
{
    public PostgresMinioFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN")) ||
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENCONNECT_TEST_MINIO_ENDPOINT")))
            Skip = "Set disposable PostgreSQL and MinIO connection settings for this integration test.";
    }
}
