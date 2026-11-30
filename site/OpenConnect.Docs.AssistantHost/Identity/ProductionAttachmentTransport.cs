using Minio;
using OpenConnect.Docs.Cloud;
using OpenConnect.Storage.Minio;

namespace OpenConnect.Docs.AssistantHost.Identity;

internal sealed class ProductionAttachmentTransport : IDisposable
{
    private readonly HttpClient _http;
    private readonly IMinioClient _client;

    internal ProductionAttachmentTransport(IConfiguration configuration, SecurityWorkerMtlsTransport transport)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(transport);
        var endpointText = configuration["OpenConnect:Storage:Minio:Endpoint"];
        var access = configuration["OpenConnect:Messaging:Attachments:Minio:AccessKey"];
        var secret = configuration["OpenConnect:Messaging:Attachments:Minio:SecretKey"];
        var bucket = configuration["OpenConnect:Messaging:Attachments:Bucket"];
        if (configuration.GetValue<bool>("Workers:MutualTls:Enabled") != true ||
            !Uri.TryCreate(endpointText, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps || endpoint.AbsolutePath != "/" ||
            !string.IsNullOrEmpty(endpoint.UserInfo) || !string.IsNullOrEmpty(endpoint.Query) || !string.IsNullOrEmpty(endpoint.Fragment) ||
            string.IsNullOrWhiteSpace(access) || string.IsNullOrWhiteSpace(secret) || access == secret ||
            access == configuration["OpenConnect:Storage:Minio:AccessKey"] || secret == configuration["OpenConnect:Storage:Minio:SecretKey"] ||
            string.IsNullOrWhiteSpace(bucket) || bucket.Length is < 3 or > 63 ||
            bucket == configuration["OpenConnect:Storage:Minio:QuarantineBucket"] || bucket == configuration["OpenConnect:Storage:Minio:ResultsBucket"] ||
            bucket.Any(character => !(character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.')))
            throw new InvalidOperationException("Attachment storage configuration is invalid.");
        _http = new HttpClient(transport.Handler, disposeHandler: false) { Timeout = TimeSpan.FromMinutes(2) };
        try
        {
            _client = new MinioClient().WithEndpoint(endpoint.Host, endpoint.Port).WithSSL()
                .WithCredentials(access, secret).WithRegion("us-east-1").WithHttpClient(_http).Build();
            Store = new MinioEncryptedAttachmentStore(_client, bucket);
        }
        catch { _http.Dispose(); throw; }
    }

    internal MinioEncryptedAttachmentStore Store { get; }

    public void Dispose()
    {
        _client.Dispose();
        _http.Dispose();
    }
}
