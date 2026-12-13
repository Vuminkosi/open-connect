using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;

namespace OpenConnect.Hosting.AspNetCore.Voice;

internal sealed class WorkerWebSocketTls : IDisposable
{
    private readonly X509Certificate2 _client;
    private readonly X509Certificate2 _authority;

    private WorkerWebSocketTls(X509Certificate2 client, X509Certificate2 authority)
    {
        _client = client;
        _authority = authority;
    }

    internal static WorkerWebSocketTls? Configure(ClientWebSocket socket, Uri endpoint, IConfiguration? configuration)
    {
        if (configuration?.GetValue<bool>("Workers:MutualTls:Enabled") != true)
            return null;
        if (!string.Equals(endpoint.Scheme, "wss", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Worker mTLS requires a secure WebSocket endpoint.");
        var certPath = configuration["Workers:MutualTls:ClientCertificatePath"];
        var keyPath = configuration["Workers:MutualTls:ClientKeyPath"];
        var caPath = configuration["Workers:MutualTls:ServerCaPath"];
        if (string.IsNullOrWhiteSpace(certPath) || string.IsNullOrWhiteSpace(keyPath) || string.IsNullOrWhiteSpace(caPath))
            throw new InvalidOperationException("Worker mTLS requires a client certificate, private key, and server CA.");

        using var pem = X509Certificate2.CreateFromPemFile(certPath, keyPath);
        var exported = pem.Export(X509ContentType.Pkcs12);
        X509Certificate2 client;
        try
        {
#if NET8_0
            client = new X509Certificate2(exported);
#else
            client = X509CertificateLoader.LoadPkcs12(exported, null);
#endif
        }
        finally { CryptographicOperations.ZeroMemory(exported); }
        try
        {
            var authority = X509Certificate2.CreateFromPem(File.ReadAllText(caPath));
            var tls = new WorkerWebSocketTls(client, authority);
            socket.Options.ClientCertificates.Add(client);
            socket.Options.RemoteCertificateValidationCallback = (_, certificate, peerChain, errors) => tls.ValidateServer(certificate, peerChain, errors);
            return tls;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private bool ValidateServer(X509Certificate? certificate, X509Chain? peerChain, SslPolicyErrors errors)
    {
        if (certificate is null || (errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0)
            return false;
        using var server = new X509Certificate2(certificate);
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(_authority);
        if (peerChain is not null)
            foreach (var element in peerChain.ChainElements.Cast<X509ChainElement>().Skip(1))
                chain.ChainPolicy.ExtraStore.Add(element.Certificate);
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        return chain.Build(server);
    }

    public void Dispose()
    {
        _client.Dispose();
        _authority.Dispose();
    }
}
