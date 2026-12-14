using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Docs.Cloud;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class SecurityWorkerMtlsTransportTests
{
    [Fact]
    public async Task PresentsClientCertificateAndRejectsWrongServerName()
    {
        using var serverKey = RSA.Create(2048);
        var serverRequest = new CertificateRequest("CN=localhost", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        serverRequest.CertificateExtensions.Add(names.Build());
        serverRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var generatedServer = serverRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var serverCertificate = X509CertificateLoader.LoadPkcs12(generatedServer.Export(X509ContentType.Pkcs12), null);
        using var clientKey = RSA.Create(2048);
        var clientRequest = new CertificateRequest("CN=docs-client", clientKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var clientCertificate = clientRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        var directory = Path.Combine(Path.GetTempPath(), "openconnect-worker-tls-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var certPath = Path.Combine(directory, "client.crt");
            var keyPath = Path.Combine(directory, "client.key");
            var caPath = Path.Combine(directory, "ca.crt");
            await File.WriteAllTextAsync(certPath, clientCertificate.ExportCertificatePem());
            await File.WriteAllTextAsync(keyPath, clientKey.ExportPkcs8PrivateKeyPem());
            await File.WriteAllTextAsync(caPath, serverCertificate.ExportCertificatePem());
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenConnect:SecurityWorker:ClientCertificatePath"] = certPath,
                ["OpenConnect:SecurityWorker:ClientKeyPath"] = keyPath,
                ["OpenConnect:SecurityWorker:ServerCaPath"] = caPath,
            }).Build();
            using var services = new ServiceCollection()
                .AddSingleton<IConfiguration>(config)
                .AddSingleton<SecurityWorkerMtlsTransport>()
                .BuildServiceProvider();
            Assert.NotNull(services.GetRequiredService<SecurityWorkerMtlsTransport>());
            using var transport = new SecurityWorkerMtlsTransport(config);
            Assert.False(transport.Handler.UseCookies);
            Assert.False(transport.Handler.AllowAutoRedirect);
            Assert.False(transport.Handler.UseProxy);
            Assert.True(transport.ValidateServer(serverCertificate, SslPolicyErrors.RemoteCertificateChainErrors));
            Assert.False(transport.ValidateServer(serverCertificate, SslPolicyErrors.RemoteCertificateNameMismatch));
            await File.WriteAllTextAsync(caPath, clientCertificate.ExportCertificatePem());
            using var untrustedTransport = new SecurityWorkerMtlsTransport(config);
            Assert.False(untrustedTransport.ValidateServer(serverCertificate, SslPolicyErrors.RemoteCertificateChainErrors));
            using var client = new HttpClient(transport.Handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(10) };
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                var accepted = AcceptOnceAsync(listener, serverCertificate, clientCertificate);
                try
                { Assert.Equal("ok", await client.GetStringAsync($"https://localhost:{port}/")); }
                catch { await accepted; throw; }
                Assert.True(await accepted);
                var wrongName = AcceptOnceAsync(listener, serverCertificate, clientCertificate);
                await Assert.ThrowsAsync<HttpRequestException>(() => client.GetStringAsync($"https://127.0.0.1:{port}/"));
                Assert.False(await wrongName);
            }
            finally { listener.Stop(); }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static async Task<bool> AcceptOnceAsync(TcpListener listener, X509Certificate2 server, X509Certificate2 client)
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
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            });
            var buffer = new byte[4096];
            if (await tls.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10)) == 0)
                return false;
            await tls.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"));
            return true;
        }
        catch (Exception exception) when (exception is IOException or AuthenticationException)
        {
            return false;
        }
    }
}
