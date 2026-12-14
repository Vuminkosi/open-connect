using System.Net;
using System.Security.Cryptography;
using Amazon.S3;
using Amazon.S3.Model;
using OpenConnect.Storage.Minio;

namespace OpenConnect.Docs.AssistantHost.Identity;

// S3 conditional PUT supplies the atomic create-if-absent operation missing from
// the MinIO SDK's public PutObject header API. The caller verifies authorization.
internal sealed class ConditionalAttachmentWriter(IAmazonS3 client, string bucket, MinioEncryptedAttachmentStore verifier)
{
    internal async Task<MinioEncryptedAttachmentReference> WriteAsync(string tenant, string app, string attachment, string key,
        ReadOnlyMemory<byte> ciphertext, string digest, CancellationToken cancellationToken)
    {
        MinioEncryptedAttachmentStore.ValidateKey(tenant, app, attachment, key);
        if (ciphertext.IsEmpty || ciphertext.Length > 25 * 1024 * 1024 || digest is not { Length: 64 } ||
            !digest.All(char.IsAsciiHexDigit) || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(ciphertext.Span), Convert.FromHexString(digest)))
            throw new ArgumentException("Invalid encrypted attachment.");
        var copy = ciphertext.ToArray();
        try
        {
            using var stream = new MemoryStream(copy, writable: false);
            var response = await client.PutObjectAsync(new PutObjectRequest
            {
                BucketName = bucket,
                Key = key,
                InputStream = stream,
                ContentType = "application/octet-stream",
                IfNoneMatch = "*",
                AutoCloseStream = false,
                UseChunkEncoding = false
            }, cancellationToken).ConfigureAwait(false);
            if (response.HttpStatusCode != HttpStatusCode.OK || string.IsNullOrWhiteSpace(response.VersionId) || response.VersionId == "null")
                throw new InvalidOperationException("Attachment storage is unavailable.");
            var verified = await verifier.ReadAsync(tenant, app, attachment, key, response.VersionId, digest, copy.Length, cancellationToken).ConfigureAwait(false);
            CryptographicOperations.ZeroMemory(verified);
            return new MinioEncryptedAttachmentReference(key, response.VersionId);
        }
        catch (AmazonS3Exception error) when (error.StatusCode == HttpStatusCode.PreconditionFailed)
        {
            return await verifier.RecoverAsync(tenant, app, attachment, key, digest, copy.Length, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Attachment storage is unavailable.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch { throw new InvalidOperationException("Attachment storage is unavailable."); }
        finally { CryptographicOperations.ZeroMemory(copy); }
    }
}
