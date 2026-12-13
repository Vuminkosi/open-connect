using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Docs.Cloud;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class CloudIdentityDiscoveryProbeTests
{
    [Fact]
    public async Task Valid_discovery_is_observed_without_sending_credentials()
    {
        var handler = new Handler(_ => Json("""{"issuer":"https://id.example/realm","authorization_endpoint":"https://id.example/authorize","token_endpoint":"https://id.example/token","jwks_uri":"https://id.example/keys"}"""));
        var probe = new CloudIdentityDiscoveryProbe(new HttpClient(handler));
        Assert.True(await probe.IsAvailableAsync("https://id.example/realm", CancellationToken.None));
        Assert.Equal("https://id.example/realm/.well-known/openid-configuration", handler.RequestUri?.ToString());
        Assert.Null(handler.Authorization);
    }

    [Theory]
    [InlineData("""{"issuer":"https://evil.example","authorization_endpoint":"https://id.example/a","token_endpoint":"https://id.example/t","jwks_uri":"https://id.example/k"}""")]
    [InlineData("""{"issuer":"https://id.example/realm","issuer":"https://id.example/realm","authorization_endpoint":"https://id.example/a","token_endpoint":"https://id.example/t","jwks_uri":"https://id.example/k"}""")]
    [InlineData("""{"issuer":"https://id.example/realm","authorization_endpoint":"https://id.example/a","token_endpoint":"http://id.example/t","jwks_uri":"https://id.example/k"}""")]
    [InlineData("not-json")]
    public async Task Invalid_metadata_is_unavailable(string document)
    {
        var probe = new CloudIdentityDiscoveryProbe(new HttpClient(new Handler(_ => Json(document))));
        Assert.False(await probe.IsAvailableAsync("https://id.example/realm", CancellationToken.None));
    }

    [Fact]
    public async Task Rejects_insecure_authorities_and_oversized_or_redirected_responses()
    {
        var calls = 0;
        var probe = new CloudIdentityDiscoveryProbe(new HttpClient(new Handler(_ => { calls++; return Json(new string('x', 65537)); })));
        Assert.False(await probe.IsAvailableAsync("http://id.example", CancellationToken.None));
        Assert.Equal(0, calls);
        Assert.False(await probe.IsAvailableAsync("https://id.example/realm", CancellationToken.None));
        var redirected = new CloudIdentityDiscoveryProbe(new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.Redirect))));
        Assert.False(await redirected.IsAvailableAsync("https://id.example/realm", CancellationToken.None));
    }

    [Fact]
    public async Task Discovery_observes_real_https_service_and_outage()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(5));
        var encoded = generated.Export(X509ContentType.Pfx);
        using var certificate = X509CertificateLoader.LoadPkcs12(encoded, null, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
        CryptographicOperations.ZeroMemory(encoded);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        await using var app = builder.Build();
        app.MapGet("/.well-known/openid-configuration", (Microsoft.AspNetCore.Http.HttpContext context) =>
        {
            var issuer = $"https://{context.Request.Host}";
            return Microsoft.AspNetCore.Http.Results.Json(new { issuer, authorization_endpoint = issuer + "/authorize", token_endpoint = issuer + "/token", jwks_uri = issuer + "/keys" });
        });
        await app.StartAsync();
        var server = app.Services.GetRequiredService<IServer>();
        var authority = Assert.Single(server.Features.Get<IServerAddressesFeature>()!.Addresses).TrimEnd('/');
        using var client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            ServerCertificateCustomValidationCallback = (_, presented, _, _) => presented is not null &&
                presented.GetCertHashString(HashAlgorithmName.SHA256) == certificate.GetCertHashString(HashAlgorithmName.SHA256)
        });
        var metadata = await client.GetStringAsync(authority + "/.well-known/openid-configuration");
        var probe = new CloudIdentityDiscoveryProbe(client);
        Assert.True(await probe.IsAvailableAsync(authority, CancellationToken.None), $"Authority: {authority}; metadata: {metadata}");
        await app.StopAsync();
        Assert.False(await probe.IsAvailableAsync(authority, CancellationToken.None));
    }

    [Fact]
    public async Task Discovery_can_be_ready_while_sign_in_remains_unverified()
    {
        var handler = new Handler(_ => Json("""{"issuer":"https://id.example/realm","authorization_endpoint":"https://id.example/authorize","token_endpoint":"https://id.example/token","jwks_uri":"https://id.example/keys"}"""));
        var probe = new CloudIdentityDiscoveryProbe(new HttpClient(handler));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenConnect:Cloud:Identity:Enabled"] = "true",
            ["OpenConnect:Cloud:Identity:Authority"] = "https://id.example/realm",
            ["OpenConnect:Cloud:Identity:ClientId"] = "client",
            ["OpenConnect:Cloud:Identity:ClientSecret"] = "credential"
        }).Build();
        var report = await new CloudReadinessService(new UnusedFactory(), probe).GetReleaseReadinessAsync(config, false, CancellationToken.None);
        Assert.True(Assert.Single(report.Components, component => component.Component == "identityDiscovery").Ready);
        Assert.False(Assert.Single(report.Components, component => component.Component == "identityProvider").Ready);
        Assert.False(report.Ready);
    }

    private sealed class UnusedFactory : IDbContextFactory<CloudControlPlaneDbContext>
    {
        public CloudControlPlaneDbContext CreateDbContext() => throw new InvalidOperationException("Unexpected database access.");
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public Uri? RequestUri { get; private set; }
        public string? Authorization { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri;
            Authorization = request.Headers.Authorization?.ToString();
            return Task.FromResult(respond(request));
        }
    }
}
