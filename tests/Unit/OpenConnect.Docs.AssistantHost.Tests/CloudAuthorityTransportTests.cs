using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Configuration;
using OpenConnect.Docs.AssistantHost.Identity;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class CloudAuthorityTransportTests
{
    [Fact]
    public async Task PresentsDedicatedClientCertificateAndRejectsWrongServerName()
    {
        using var serverKey = RSA.Create(2048);
        var serverRequest = new CertificateRequest("CN=localhost", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        serverRequest.CertificateExtensions.Add(names.Build());
        serverRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var generatedServer = serverRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var server = X509CertificateLoader.LoadPkcs12(generatedServer.Export(X509ContentType.Pkcs12), null);
        using var clientKey = RSA.Create(2048);
        var clientRequest = new CertificateRequest("CN=app-client", clientKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var clientCertificate = clientRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        var directory = Path.Combine(Path.GetTempPath(), "openconnect-authority-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            var pfx = Path.Combine(directory, "client.pfx");
            var ca = Path.Combine(directory, "ca.crt");
            await File.WriteAllBytesAsync(pfx, clientCertificate.Export(X509ContentType.Pkcs12, "fixture-password"));
            await File.WriteAllTextAsync(ca, server.ExportCertificatePem());
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenConnect:Cloud:AuthorityOrigin"] = $"https://localhost:{port}/",
                ["OpenConnect:Cloud:AuthorityServerCaPath"] = ca,
                ["OpenConnect:CloudPrivacy:CertificatePath"] = pfx,
                ["OpenConnect:CloudPrivacy:CertificatePassword"] = "fixture-password",
            }).Build();
            using var transport = new CloudAuthorityTransport(config);
            Assert.True(transport.ValidateServer(server, SslPolicyErrors.RemoteCertificateChainErrors));
            Assert.False(transport.ValidateServer(server, SslPolicyErrors.RemoteCertificateNameMismatch));
            var accepted = AcceptOnceAsync(listener, server, clientCertificate);
            Assert.Equal("ok", await transport.Client.GetStringAsync("/"));
            Assert.True(await accepted);
            var wrongName = AcceptOnceAsync(listener, server, clientCertificate);
            await Assert.ThrowsAsync<HttpRequestException>(() => transport.Client.GetStringAsync($"https://127.0.0.1:{port}/"));
            Assert.False(await wrongName);
            await File.WriteAllTextAsync(ca, clientCertificate.ExportCertificatePem());
            using var untrusted = new CloudAuthorityTransport(config);
            Assert.False(untrusted.ValidateServer(server, SslPolicyErrors.RemoteCertificateChainErrors));
            var untrustedConnection = AcceptOnceAsync(listener, server, clientCertificate);
            await Assert.ThrowsAsync<HttpRequestException>(() => untrusted.Client.GetStringAsync("/"));
            Assert.False(await untrustedConnection);
        }
        finally { listener.Stop(); Directory.Delete(directory, recursive: true); }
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
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck
            });
            var buffer = new byte[4096];
            if (await tls.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10)) == 0)
                return false;
            await tls.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"));
            return true;
        }
        catch (Exception exception) when (exception is IOException or AuthenticationException) { return false; }
    }
}
