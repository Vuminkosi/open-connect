using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Configuration;
using OpenConnect.Docs.AssistantHost.Identity;
using OpenConnect.Docs.Cloud;
using OpenConnect.Storage.Minio;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class ConditionalAttachmentMtlsTests
{
    [Fact]
    public async Task ConditionalUploadUsesClientCertificateAndRejectsWrongHost()
    {
        using var serverKey = RSA.Create(2048);
        var serverRequest = new CertificateRequest("CN=localhost", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        serverRequest.CertificateExtensions.Add(names.Build());
        serverRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var generated = serverRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var server = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pkcs12), null);
        using var clientKey = RSA.Create(2048);
        var clientRequest = new CertificateRequest("CN=application-client", clientKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var clientCertificate = clientRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        var directory = Path.Combine(Path.GetTempPath(), "oc-attachment-tls-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            var certPath = Path.Combine(directory, "client.crt");
            var keyPath = Path.Combine(directory, "client.key");
            var caPath = Path.Combine(directory, "ca.crt");
            await File.WriteAllTextAsync(certPath, clientCertificate.ExportCertificatePem());
            await File.WriteAllTextAsync(keyPath, clientKey.ExportPkcs8PrivateKeyPem());
            await File.WriteAllTextAsync(caPath, server.ExportCertificatePem());
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            IConfiguration Configuration(string host) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Workers:MutualTls:Enabled"] = "true",
                ["Workers:MutualTls:ClientCertificatePath"] = certPath,
                ["Workers:MutualTls:ClientKeyPath"] = keyPath,
                ["Workers:MutualTls:ServerCaPath"] = caPath,
                ["OpenConnect:Storage:Minio:Endpoint"] = $"https://{host}:{port}/",
                ["OpenConnect:Messaging:Attachments:Minio:AccessKey"] = "attachment-access",
                ["OpenConnect:Messaging:Attachments:Minio:SecretKey"] = "attachment-secret",
                ["OpenConnect:Messaging:Attachments:Bucket"] = "attachment-bucket"
            }).Build();
            async Task ProbeAsync(string host)
            {
                var config = Configuration(host);
                using var tls = new SecurityWorkerMtlsTransport(config, "Workers:MutualTls");
                using var transport = new ProductionAttachmentTransport(config, tls);
                const string tenant = "01ARZ3NDEKTSV4RRFFQ69G5FAV";
                const string attachment = "01ARZ3NDEKTSV4RRFFQ69G5FAW";
                var app = Guid.NewGuid().ToString("D");
                var data = new byte[] { 1, 2, 3 };
                var key = MinioEncryptedAttachmentStore.CreateObjectKey(tenant, app, attachment);
                await Assert.ThrowsAsync<InvalidOperationException>(() => transport.Writer.WriteAsync(tenant, app, attachment,
                    key, data, Convert.ToHexString(SHA256.HashData(data)), default));
            }
            var accepted = AcceptAsync(listener, server, clientCertificate);
            await ProbeAsync("localhost");
            Assert.True(await accepted);
            var rejected = AcceptAsync(listener, server, clientCertificate);
            await ProbeAsync("127.0.0.1");
            Assert.False(await rejected);
        }
        finally
        {
            listener.Stop();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<bool> AcceptAsync(TcpListener listener, X509Certificate2 server, X509Certificate2 client)
    {
        using var connection = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10));
        using var tls = new SslStream(connection.GetStream(), false, (_, certificate, _, _) =>
            certificate is not null && certificate.GetCertHashString() == client.GetCertHashString());
        try
        {
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = server,
                ClientCertificateRequired = true,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            });
            var buffer = new byte[8192];
            var count = await tls.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            var request = Encoding.ASCII.GetString(buffer, 0, count);
            var correct = request.StartsWith("PUT /attachment-bucket/", StringComparison.Ordinal) &&
                request.Contains("If-None-Match: *", StringComparison.OrdinalIgnoreCase) &&
                request.Contains("Authorization: AWS4-HMAC-SHA256", StringComparison.OrdinalIgnoreCase);
            const string body = "<Error><Code>ServiceUnavailable</Code><Message>Unavailable</Message></Error>";
            await tls.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 503 Service Unavailable\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
            return correct;
        }
        catch (IOException) { return false; }
        catch (System.Security.Authentication.AuthenticationException) { return false; }
    }
}
