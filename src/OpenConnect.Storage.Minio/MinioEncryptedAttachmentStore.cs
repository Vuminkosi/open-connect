using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Minio;
using Minio.DataModel.Args;

namespace OpenConnect.Storage.Minio;

/// <summary>Identifies a verified immutable encrypted object version.</summary>
public sealed record MinioEncryptedAttachmentReference(string ObjectKey, string VersionId);

/// <summary>Stores and reads an exact immutable version of encrypted attachment data.</summary>
/// <remarks>The caller must enforce tenant authorization and configure a private versioned bucket and authenticated transport.</remarks>
public sealed class MinioEncryptedAttachmentStore(IMinioClient client, string bucket)
{
    private const int MaximumBytes = 25 * 1024 * 1024;
    private static readonly Regex Identifier = new(@"\A[0-7][0-9A-HJKMNP-TV-Z]{25}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>Writes ciphertext and returns its exact verified object version.</summary>
    public async Task<MinioEncryptedAttachmentReference> WriteAsync(string tenantId, string applicationId, string attachmentId, ReadOnlyMemory<byte> ciphertext,
        string sha256, CancellationToken cancellationToken = default)
    {
        var key = ObjectPrefix(tenantId, applicationId, attachmentId) + Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        ValidateBucket();
        var expected = Digest(sha256);
        if (ciphertext.IsEmpty || ciphertext.Length > MaximumBytes || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(ciphertext.Span), expected))
            throw new ArgumentException("Invalid encrypted attachment.");
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var versioning = await client.GetVersioningAsync(new GetVersioningArgs().WithBucket(bucket), cancellationToken).ConfigureAwait(false);
            if (versioning?.Status != "Enabled") throw new InvalidOperationException();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { throw new InvalidOperationException("Attachment storage is unavailable."); }
        var bytes = ciphertext.ToArray();
        string? version = null;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var uploaded = await client.PutObjectAsync(new PutObjectArgs().WithBucket(bucket).WithObject(key).WithStreamData(stream)
                .WithObjectSize(bytes.Length).WithContentType("application/octet-stream"), cancellationToken).ConfigureAwait(false);
            if (!MinioDocumentWriter.IsSuccessfulUpload(uploaded, key, bytes.Length)) throw new InvalidOperationException("Attachment storage is unavailable.");
            var observed = await client.StatObjectAsync(new StatObjectArgs().WithBucket(bucket).WithObject(key), cancellationToken).ConfigureAwait(false);
            if (observed is null || observed.DeleteMarker || observed.Size != bytes.Length || !ValidVersion(observed.VersionId) ||
                !MinioDocumentWriter.MatchingEntityTags(uploaded.Etag, observed.ETag)) throw new InvalidOperationException("Attachment storage is unavailable.");
            version = observed.VersionId;
            var verified = await ReadAsync(tenantId, applicationId, attachmentId, key, version!, sha256, bytes.Length, cancellationToken).ConfigureAwait(false);
            CryptographicOperations.ZeroMemory(verified);
            return new MinioEncryptedAttachmentReference(key, version!);
        }
        catch (Exception exception)
        {
            if (version is not null)
            {
                try
                {
                    using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await client.RemoveObjectAsync(new RemoveObjectArgs().WithBucket(bucket).WithObject(key).WithVersionId(version), cleanup.Token).ConfigureAwait(false);
                }
                catch { }
            }
            if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
            throw new InvalidOperationException("Attachment storage is unavailable.");
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>Reads and verifies ciphertext for the exact supplied version and expected size and digest.</summary>
    public async Task<byte[]> ReadAsync(string tenantId, string applicationId, string attachmentId, string objectKey, string version, string sha256,
        int expectedSize, CancellationToken cancellationToken = default)
    {
        var prefix = ObjectPrefix(tenantId, applicationId, attachmentId);
        if (objectKey is null || !objectKey.StartsWith(prefix, StringComparison.Ordinal) || objectKey.Length != prefix.Length + 64 ||
            !objectKey.AsSpan(prefix.Length).ToString().All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            throw new ArgumentException("Invalid encrypted attachment reference.");
        var key = objectKey;
        ValidateBucket();
        var expected = Digest(sha256);
        if (!ValidVersion(version) || expectedSize is <= 0 or > MaximumBytes) throw new ArgumentException("Invalid encrypted attachment reference.");
        using var buffer = new MemoryStream(expectedSize);
        var copied = false;
        try
        {
            var args = new GetObjectArgs().WithBucket(bucket).WithObject(key).WithVersionId(version).WithCallbackStream(async (source, token) =>
            {
                var chunk = new byte[81920];
                try
                {
                    int count;
                    while ((count = await source.ReadAsync(chunk, token).ConfigureAwait(false)) > 0)
                    {
                        if (buffer.Length + count > expectedSize) throw new InvalidOperationException("Attachment storage verification failed.");
                        await buffer.WriteAsync(chunk.AsMemory(0, count), token).ConfigureAwait(false);
                    }
                    copied = true;
                }
                finally { CryptographicOperations.ZeroMemory(chunk); }
            });
            var stat = await client.GetObjectAsync(args, cancellationToken).ConfigureAwait(false);
            if (!copied || stat is null || stat.DeleteMarker || stat.VersionId != version || stat.Size != expectedSize || buffer.Length != expectedSize ||
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(buffer.GetBuffer().AsSpan(0, expectedSize)), expected))
                throw new InvalidOperationException("Attachment storage verification failed.");
            return buffer.ToArray();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { throw new InvalidOperationException("Attachment storage is unavailable."); }
        finally { if (buffer.TryGetBuffer(out var segment)) CryptographicOperations.ZeroMemory(segment.AsSpan()); }
    }

    private static string ObjectPrefix(string tenant, string application, string attachment)
    {
        if (tenant is null || !Identifier.IsMatch(tenant) || attachment is null || !Identifier.IsMatch(attachment) ||
            !Guid.TryParseExact(application, "D", out var app) || app == Guid.Empty || app.ToString("D") != application)
            throw new ArgumentException("Invalid encrypted attachment scope.");
        static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
        return $"v1/tenants/{Hash(tenant)}/applications/{Hash(application)}/attachments/{Hash(attachment)}/";
    }

    private void ValidateBucket()
    {
        ArgumentNullException.ThrowIfNull(client);
        if (string.IsNullOrWhiteSpace(bucket) || bucket.Length is < 3 or > 63 || bucket.Any(c => !(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.')))
            throw new ArgumentException("Invalid private bucket.");
    }

    private static byte[] Digest(string value)
    {
        if (value is not { Length: 64 } || !value.All(Uri.IsHexDigit)) throw new ArgumentException("Invalid encrypted attachment digest.");
        return Convert.FromHexString(value);
    }

    private static bool ValidVersion(string? value) => !string.IsNullOrWhiteSpace(value) && value != "null" &&
        value.Length <= 128 && !value.Any(char.IsControl);
}
