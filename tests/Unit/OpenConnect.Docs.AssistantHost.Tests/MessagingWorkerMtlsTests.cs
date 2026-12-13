using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Configuration;
using OpenConnect.Docs.AssistantHost.Identity;
using OpenConnect.Docs.Cloud;
using OpenConnect.IMessaging;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class MessagingWorkerMtlsTests
{
    [Fact]
    public async Task WorkerProbeUsesMutualTlsAndSignedCredentials()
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
        var clientRequest = new CertificateRequest("CN=app-client", clientKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var clientCertificate = clientRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        var directory = Path.Combine(Path.GetTempPath(), "openconnect-worker-tls-" + Guid.NewGuid().ToString("N"));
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
                ["Workers:IMessaging:Endpoint"] = $"https://{host}:{port}/",
                ["OPENCONNECT_WORKER_TOKEN"] = "worker-token",
                ["OPENCONNECT_WORKER_SIGNING_KEY"] = string.Concat(Enumerable.Repeat("ab", 32))
            }).Build();
            async Task<bool> ProbeAsync(string host)
            {
                var config = Configuration(host);
                using var transport = new SecurityWorkerMtlsTransport(config, "Workers:MutualTls");
                using var worker = ProductionMessagingWorkerTransport.Create(config, transport, TimeProvider.System);
                return (await worker.CheckReadinessAsync()).IsReady;
            }
            var goodServer = AcceptAsync(listener, server, clientCertificate);
            Assert.True(await ProbeAsync("localhost"));
            Assert.True(await goodServer);
            var badServer = AcceptAsync(listener, server, clientCertificate);
            Assert.False(await ProbeAsync("127.0.0.1"));
            Assert.False(await badServer);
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
            var buffer = new byte[4096];
            var count = await tls.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            var headers = Encoding.ASCII.GetString(buffer, 0, count);
            var signature = MessagingWorkerClient.ComputeSignatureHex(Enumerable.Repeat((byte)0xab, 32).ToArray(), []);
            if (!headers.Contains("GET /internal/v1/capabilities", StringComparison.Ordinal) ||
                !headers.Contains("Authorization: Bearer worker-token", StringComparison.OrdinalIgnoreCase) ||
                !headers.Contains("X-OpenConnect-Signature: " + signature, StringComparison.OrdinalIgnoreCase))
                return false;
            const string body = "{\"capabilities\":[{\"id\":\"messaging.inapp.send\",\"state\":\"ready\"},{\"id\":\"messaging.inapp.receive\",\"state\":\"ready\"}]}";
            await tls.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
            return true;
        }
        catch (IOException) { return false; }
        catch (System.Security.Authentication.AuthenticationException) { return false; }
    }
}
