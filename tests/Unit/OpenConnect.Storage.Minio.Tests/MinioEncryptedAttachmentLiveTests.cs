using System.Security.Cryptography;
using Minio;
using Minio.DataModel.Args;
using Xunit;

namespace OpenConnect.Storage.Minio.Tests;

public sealed class MinioEncryptedAttachmentLiveFactAttribute : FactAttribute
{
    public MinioEncryptedAttachmentLiveFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OPENCONNECT_TEST_MINIO_ENDPOINT")))
            Skip = "Set OPENCONNECT_TEST_MINIO_ENDPOINT and credentials for a disposable MinIO server.";
    }
}

public sealed class MinioEncryptedAttachmentLiveTests
{
    [MinioEncryptedAttachmentRestrictedFact]
    public async Task RestrictedAccountRecoversAndVerifiesPreparedUploads()
    {
        var endpoint = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_MINIO_ENDPOINT")!;
        var access = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_MINIO_RESTRICTED_ACCESS")!;
        var secret = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_MINIO_RESTRICTED_SECRET")!;
        var bucket = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_MINIO_RESTRICTED_BUCKET")!;
        using var client = new MinioClient().WithEndpoint(endpoint).WithCredentials(access, secret).WithRegion("us-east-1").Build();
        var storage = new MinioEncryptedAttachmentStore(client, bucket);
        var app = Guid.NewGuid().ToString("D");
        const string tenant = "01ARZ3NDEKTSV4RRFFQ69G5FAV";
        const string attachment = "01ARZ3NDEKTSV4RRFFQ69G5FAW";
        var data = RandomNumberGenerator.GetBytes(1024);
        var digest = Convert.ToHexString(SHA256.HashData(data));
        var key = MinioEncryptedAttachmentStore.CreateObjectKey(tenant, app, attachment);
        Assert.Null(await storage.RecoverAsync(tenant, app, attachment, key, digest, data.Length));
        var saved = await storage.WritePreparedAsync(tenant, app, attachment, key, data, digest);
        Assert.Equal(saved, await storage.RecoverAsync(tenant, app, attachment, key, digest, data.Length));
        Assert.Equal(data, await storage.ReadAsync(tenant, app, attachment, key, saved.VersionId, digest, data.Length));
        await client.RemoveObjectAsync(new RemoveObjectArgs().WithBucket(bucket).WithObject(key).WithVersionId(saved.VersionId));
    }

    [MinioEncryptedAttachmentLiveFact]
    public async Task StoresAndReadsVerifiedCiphertextOnVersionedMinio()
    {
        var endpoint = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_MINIO_ENDPOINT")!;
        var access = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_MINIO_ACCESS")!;
        var secret = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_MINIO_SECRET")!;
        using var client = new MinioClient().WithEndpoint(endpoint).WithCredentials(access, secret).WithRegion("us-east-1").Build();
        var bucket = "oc-attachment-" + Guid.NewGuid().ToString("N");
        await client.MakeBucketAsync(new MakeBucketArgs().WithBucket(bucket));
        await client.SetVersioningAsync(new SetVersioningArgs().WithBucket(bucket).WithVersioningEnabled());
        var storage = new MinioEncryptedAttachmentStore(client, bucket);
        var app = Guid.NewGuid().ToString("D");
        const string tenant = "01ARZ3NDEKTSV4RRFFQ69G5FAV";
        const string attachment = "01ARZ3NDEKTSV4RRFFQ69G5FAW";
        var data = RandomNumberGenerator.GetBytes(1024);
        var digest = Convert.ToHexString(SHA256.HashData(data));
        var key = MinioEncryptedAttachmentStore.CreateObjectKey(tenant, app, attachment);
        Assert.Null(await storage.RecoverAsync(tenant, app, attachment, key, digest, data.Length));
        var saved = await storage.WritePreparedAsync(tenant, app, attachment, key, data, digest);
        try
        {
            Assert.Equal(saved, await storage.RecoverAsync(tenant, app, attachment, key, digest, data.Length));
            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.RecoverAsync(tenant, app, attachment, key, new string('0', 64), data.Length));
            Assert.Equal(data, await storage.ReadAsync(tenant, app, attachment, saved.ObjectKey, saved.VersionId, digest, data.Length));
            await Assert.ThrowsAsync<ArgumentException>(() => storage.ReadAsync(tenant, Guid.NewGuid().ToString("D"), attachment,
                saved.ObjectKey, saved.VersionId, digest, data.Length));
        }
        finally
        {
            await client.RemoveObjectAsync(new RemoveObjectArgs().WithBucket(bucket).WithObject(saved.ObjectKey).WithVersionId(saved.VersionId));
            await client.RemoveBucketAsync(new RemoveBucketArgs().WithBucket(bucket));
        }
    }
}

public sealed class MinioEncryptedAttachmentRestrictedFactAttribute : FactAttribute
{
    public MinioEncryptedAttachmentRestrictedFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OPENCONNECT_TEST_MINIO_RESTRICTED_ACCESS")))
            Skip = "Set disposable restricted MinIO credentials and bucket for this integration test.";
    }
}
