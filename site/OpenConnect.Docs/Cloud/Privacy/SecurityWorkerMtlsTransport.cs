using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;

namespace OpenConnect.Docs.Cloud;

internal sealed class SecurityWorkerMtlsTransport : IDisposable
{
    private readonly X509Certificate2 _clientCertificate;
    private readonly X509Certificate2 _authority;

    public SecurityWorkerMtlsTransport(IConfiguration configuration) : this(configuration, "OpenConnect:SecurityWorker")
    {
    }

    internal SecurityWorkerMtlsTransport(IConfiguration configuration, string configurationPrefix)
    {
        var certificatePath = configuration[$"{configurationPrefix}:ClientCertificatePath"];
        var keyPath = configuration[$"{configurationPrefix}:ClientKeyPath"];
        var authorityPath = configuration[$"{configurationPrefix}:ServerCaPath"];
        if (string.IsNullOrWhiteSpace(certificatePath) || string.IsNullOrWhiteSpace(keyPath) || string.IsNullOrWhiteSpace(authorityPath))
            throw new InvalidOperationException("Security worker mTLS requires a client certificate, private key, and server CA.");

        using var pemCertificate = X509Certificate2.CreateFromPemFile(certificatePath, keyPath);
        var exported = pemCertificate.Export(X509ContentType.Pkcs12);
        try
        { _clientCertificate = X509CertificateLoader.LoadPkcs12(exported, null); }
        finally { CryptographicOperations.ZeroMemory(exported); }
        try
        {
            _authority = X509Certificate2.CreateFromPem(File.ReadAllText(authorityPath));
        }
        catch
        {
            _clientCertificate.Dispose();
            throw;
        }

        Handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            SslOptions = new SslClientAuthenticationOptions
            {
                ClientCertificates = new X509CertificateCollection { _clientCertificate },
                LocalCertificateSelectionCallback = (_, _, _, _, _) => _clientCertificate,
                RemoteCertificateValidationCallback = (_, certificate, peerChain, errors) => ValidateServer(certificate, errors, peerChain),
            },
        };
    }

    internal SocketsHttpHandler Handler { get; }

    internal bool ValidateServer(X509Certificate? certificate, SslPolicyErrors errors, X509Chain? peerChain = null)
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
        chain.ChainPolicy.ApplicationPolicy.Add(new System.Security.Cryptography.Oid("1.3.6.1.5.5.7.3.1"));
        return chain.Build(server);
    }

    public void Dispose()
    {
        Handler.Dispose();
        _clientCertificate.Dispose();
        _authority.Dispose();
    }
}
