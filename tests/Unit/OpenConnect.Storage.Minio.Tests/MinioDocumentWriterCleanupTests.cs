using System.Text;
using OpenConnect.Storage.Minio;
using Xunit;

namespace OpenConnect.Storage.Minio.Tests;

public sealed class MinioDocumentWriterCleanupTests
{
    [Theory]
    [InlineData("matching", 1)]
    [InlineData("different", 0)]
    public async Task InvalidStat_DeletesOnlyTheVersionBoundToTheUpload(string observedTag, int expectedDeletes)
    {
        var deleted = new List<string>();
        var writer = new MinioDocumentWriter(
            authorize: (_, _) => ValueTask.FromResult(true),
            scan: (_, _) => Task.CompletedTask,
            write: (_, _, _) => throw new InvalidOperationException(),
            read: (_, _, _) => throw new InvalidOperationException(),
            deleteVersion: (_, version, _) => { deleted.Add(version); return Task.CompletedTask; });

        await Assert.ThrowsAsync<InvalidOperationException>(() => writer.VerifyObservedVersionAsync(
            "object", 10, "matching", "version-1", observedTag, 9, false, CancellationToken.None));
        Assert.Equal(expectedDeletes, deleted.Count);
        if (expectedDeletes == 1)
            Assert.Equal("version-1", deleted[0]);
    }

    [Fact]
    public async Task StoreAsync_compensates_and_deletes_orphan_version_when_post_write_verification_fails()
    {
        var tenantId = "01ARZ3NDEKTSV4RRFFQ69G5FAV";
        var deletedVersions = new List<(string Key, string Version)>();

        var writer = new MinioDocumentWriter(
            authorize: (_, _) => ValueTask.FromResult(true),
            scan: (_, _) => Task.CompletedTask,
            write: (_, _, _) => Task.FromResult("ver-orphan-123"),
            read: (_, _, _) => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes("corrupted-bytes"))),
            deleteVersion: (key, version, _) =>
            {
                deletedVersions.Add((key, version));
                return Task.CompletedTask;
            });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            writer.StoreAsync(tenantId, Encoding.UTF8.GetBytes("clean-original-payload")));

        var deleted = Assert.Single(deletedVersions);
        Assert.Equal("ver-orphan-123", deleted.Version);
        Assert.Contains("/documents/", deleted.Key, StringComparison.Ordinal);
    }
}
