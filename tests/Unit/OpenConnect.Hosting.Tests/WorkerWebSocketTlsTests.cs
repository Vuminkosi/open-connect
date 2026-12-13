using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Configuration;
using OpenConnect.Hosting.AspNetCore.Voice;
using Xunit;

namespace OpenConnect.Hosting.Tests;

public sealed class WorkerWebSocketTlsTests
{
    [Fact]
    public async Task SecureWebSocketPresentsClientCertificateAndRejectsWrongHost()
    {
        using var serverKey = RSA.Create(2048);
        var serverRequest = new CertificateRequest("CN=localhost", serverKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        serverRequest.CertificateExtensions.Add(names.Build());
        serverRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        using var generatedServer = serverRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
#if NET8_0
        using var server = new X509Certificate2(generatedServer.Export(X509ContentType.Pkcs12));
#else
        using var server = X509CertificateLoader.LoadPkcs12(generatedServer.Export(X509ContentType.Pkcs12), null);
#endif
        using var clientKey = RSA.Create(2048);
        var request = new CertificateRequest("CN=app-client", clientKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var client = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        var directory = Path.Combine(Path.GetTempPath(), "openconnect-wss-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var certPath = Path.Combine(directory, "client.crt");
            var keyPath = Path.Combine(directory, "client.key");
            var caPath = Path.Combine(directory, "ca.crt");
            await File.WriteAllTextAsync(certPath, client.ExportCertificatePem());
            await File.WriteAllTextAsync(keyPath, clientKey.ExportPkcs8PrivateKeyPem());
            await File.WriteAllTextAsync(caPath, server.ExportCertificatePem());
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Workers:MutualTls:Enabled"] = "true",
                ["Workers:MutualTls:ClientCertificatePath"] = certPath,
                ["Workers:MutualTls:ClientKeyPath"] = keyPath,
                ["Workers:MutualTls:ServerCaPath"] = caPath,
            }).Build();
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                var port = ((IPEndPoint)listener.LocalEndpoint).Port;
                using var socket = new ClientWebSocket();
                var uri = new Uri($"wss://localhost:{port}/");
                using var tls = WorkerWebSocketTls.Configure(socket, uri, config);
                var serverTask = AcceptOnceAsync(listener, server, client);
                await socket.ConnectAsync(uri, CancellationToken.None);
                Assert.True(await serverTask);
                using var wrongSocket = new ClientWebSocket();
                var wrongUri = new Uri($"wss://127.0.0.1:{port}/");
                using var wrongTls = WorkerWebSocketTls.Configure(wrongSocket, wrongUri, config);
                var wrongTask = AcceptOnceAsync(listener, server, client);
                await Assert.ThrowsAsync<WebSocketException>(() => wrongSocket.ConnectAsync(wrongUri, CancellationToken.None));
                Assert.False(await wrongTask);
                await File.WriteAllTextAsync(caPath, client.ExportCertificatePem());
                using var untrustedSocket = new ClientWebSocket();
                using var untrustedTls = WorkerWebSocketTls.Configure(untrustedSocket, uri, config);
                var untrustedTask = AcceptOnceAsync(listener, server, client);
                await Assert.ThrowsAsync<WebSocketException>(() => untrustedSocket.ConnectAsync(uri, CancellationToken.None));
                Assert.False(await untrustedTask);
                using var insecure = new ClientWebSocket();
                Assert.Throws<InvalidOperationException>(() => WorkerWebSocketTls.Configure(insecure, new Uri("ws://localhost/"), config));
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
            var buffer = new byte[8192];
            var count = await tls.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            if (count == 0)
                return false;
            var header = Encoding.ASCII.GetString(buffer, 0, count);
            var key = header.Split("\r\n").Single(line => line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase)).Split(':', 2)[1].Trim();
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await tls.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"));
            return true;
        }
        catch (Exception exception) when (exception is IOException or AuthenticationException)
        {
            return false;
        }
    }
}
