using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace OpenConnect.Docs.AssistantHost.Identity;

// Dedicated application-gateway identity and CA-only trust for the Cloud authority.
internal sealed class CloudAuthorityTransport : IDisposable
{
    private readonly X509Certificate2 _clientCertificate;
    private readonly X509Certificate2 _authority;
    private readonly SocketsHttpHandler _handler;

    public CloudAuthorityTransport(IConfiguration configuration)
    {
        var rawOrigin = configuration["OpenConnect:Cloud:AuthorityOrigin"];
        var certificatePath = configuration["OpenConnect:CloudPrivacy:CertificatePath"];
        var certificatePassword = configuration["OpenConnect:CloudPrivacy:CertificatePassword"];
        var authorityPath = configuration["OpenConnect:Cloud:AuthorityServerCaPath"];
        if (!Uri.TryCreate(rawOrigin, UriKind.Absolute, out var origin) || origin.Scheme != Uri.UriSchemeHttps ||
            origin.AbsolutePath != "/" || !string.IsNullOrEmpty(origin.UserInfo) || !string.IsNullOrEmpty(origin.Query) ||
            !string.IsNullOrEmpty(origin.Fragment) || string.IsNullOrWhiteSpace(certificatePath) ||
            string.IsNullOrWhiteSpace(certificatePassword) || string.IsNullOrWhiteSpace(authorityPath))
            throw new InvalidOperationException("Cloud authority transport configuration is incomplete.");
        _clientCertificate = X509CertificateLoader.LoadPkcs12FromFile(certificatePath, certificatePassword);
        if (!_clientCertificate.HasPrivateKey)
        {
            _clientCertificate.Dispose();
            throw new InvalidOperationException("Cloud authority client identity is unavailable.");
        }
        try
        { _authority = X509Certificate2.CreateFromPem(File.ReadAllText(authorityPath)); }
        catch { _clientCertificate.Dispose(); throw; }
        _handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            SslOptions = new SslClientAuthenticationOptions
            {
                ClientCertificates = new X509CertificateCollection { _clientCertificate },
                LocalCertificateSelectionCallback = (_, _, _, _, _) => _clientCertificate,
                RemoteCertificateValidationCallback = (_, certificate, chain, errors) => ValidateServer(certificate, errors, chain),
            }
        };
        Client = new HttpClient(_handler, disposeHandler: false) { BaseAddress = origin, Timeout = TimeSpan.FromSeconds(15) };
    }

    internal HttpClient Client { get; }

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
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
        return chain.Build(server);
    }

    public void Dispose()
    {
        Client.Dispose();
        _handler.Dispose();
        _clientCertificate.Dispose();
        _authority.Dispose();
    }
}
