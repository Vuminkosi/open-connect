using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Docs.AssistantHost.Voice;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class VoiceReadinessMtlsTests
{
    [Fact]
    public async Task ReadinessProbeUsesClientCertificateAndRejectsWrongHostname()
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
        var request = new CertificateRequest("CN=application-client", clientKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var client = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        var directory = Path.Combine(Path.GetTempPath(), "openconnect-readiness-tls-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        try
        {
            var certPath = Path.Combine(directory, "client.crt");
            var keyPath = Path.Combine(directory, "client.key");
            var caPath = Path.Combine(directory, "ca.crt");
            await File.WriteAllTextAsync(certPath, client.ExportCertificatePem());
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
                ["Workers:Transcription:RealtimeLocalOnly"] = "true",
                ["Workers:Transcription:Endpoint"] = $"https://{host}:{port}/",
                ["OPENCONNECT_WORKER_TOKEN"] = "worker-token",
            }).Build();

            async Task<bool> ProbeAsync(string host)
            {
                var config = Configuration(host);
                var services = new ServiceCollection().AddSingleton(config).AddLogging();
                VoiceReadinessRegistration.AddVoiceReadiness(services, config);
                using var provider = services.BuildServiceProvider();
                return await provider.GetRequiredService<DocumentationVoiceReadiness>().IsAvailableAsync(CancellationToken.None);
            }

            var goodServer = AcceptOnceAsync(listener, server, client);
            Assert.True(await ProbeAsync("localhost"));
            Assert.True(await goodServer);
            var badServer = AcceptOnceAsync(listener, server, client);
            Assert.False(await ProbeAsync("127.0.0.1"));
            Assert.False(await badServer);
        }
        finally
        {
            listener.Stop();
            Directory.Delete(directory, recursive: true);
        }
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
            var count = await tls.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            if (count == 0)
                return false;
            var headers = Encoding.ASCII.GetString(buffer, 0, count);
            if (!headers.Contains("GET /internal/v1/realtime/local/model-ready", StringComparison.Ordinal) ||
                !headers.Contains("Authorization: Bearer worker-token", StringComparison.OrdinalIgnoreCase))
                return false;
            const string body = "{\"modelReady\":true}";
            await tls.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
            return true;
        }
        catch (IOException) { return false; }
        catch (System.Security.Authentication.AuthenticationException) { return false; }
    }
}
