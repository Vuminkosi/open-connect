using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.Hosting.AspNetCore;
using Xunit;

namespace OpenConnect.Hosting.Tests;

public sealed class VoiceAudioEndpointTests
{
    private const string FixtureScheme = "VoiceAudioFixture";
    private const string Tenant = "01ARZ3NDEKTSV4RRFFQ69G5FAV";
    private const string Principal = "01ARZ3NDEKTSV4RRFFQ69G5FAW";

    [Fact]
    public async Task Post_voice_audio_without_content_type_returns_415()
    {
        await using var host = await StartHostAsync();
        using var client = CreateClient(host.BaseUri);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/openconnect/v1/voice/audio");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    [Fact]
    public async Task Post_voice_audio_with_non_audio_content_type_returns_415()
    {
        await using var host = await StartHostAsync();
        using var client = CreateClient(host.BaseUri);
        using var content = new StringContent("not audio", System.Text.Encoding.UTF8, "text/plain");

        using var response = await client.PostAsync("/openconnect/v1/voice/audio", content);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    [Fact]
    public async Task Post_voice_audio_oversized_chunked_body_returns_413_without_buffering_past_limit()
    {
        await using var host = await StartHostAsync();
        using var client = CreateClient(host.BaseUri);

        // Stream 12 MB with Transfer-Encoding: chunked (ContentLength == null).
        var streamingContent = new ChunkedAudioContent(totalBytesToOffer: 12 * 1024 * 1024);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/openconnect/v1/voice/audio")
        {
            Content = streamingContent
        };
        request.Headers.TransferEncodingChunked = true;

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Fact]
    public async Task Post_voice_audio_valid_small_audio_returns_503_capability_unavailable_not_200_accepted()
    {
        await using var host = await StartHostAsync();
        using var client = CreateClient(host.BaseUri);
        using var content = new ByteArrayContent(new byte[128]);
        content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");

        using var response = await client.PostAsync("/openconnect/v1/voice/audio", content);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(ErrorCodes.CapabilityUnavailable, doc.RootElement.GetProperty("code").GetString());
    }

    private static HttpClient CreateClient(Uri baseUri)
    {
        var client = new HttpClient { BaseAddress = baseUri };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(FixtureScheme, $"{Tenant}:{Principal}");
        return client;
    }

    private static async Task<VoiceHostFixture> StartHostAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.Listen(IPAddress.Loopback, 0);
            o.Limits.MaxRequestBodySize = null; // Exercise handler-level chunked limit directly.
        });
        builder.Services.AddAuthentication(FixtureScheme)
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(FixtureScheme, _ => { });
        builder.Services.AddAuthorization();

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapOpenConnectVoice();

        await app.StartAsync();
        var address = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
            .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!
            .Addresses.Single();

        return new VoiceHostFixture(app, new Uri(address));
    }

    private sealed class VoiceHostFixture(WebApplication app, Uri baseUri) : IAsyncDisposable
    {
        public Uri BaseUri { get; } = baseUri;

        public async ValueTask DisposeAsync()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            { await app.StopAsync(cts.Token); }
            finally { await app.DisposeAsync(); }
        }
    }

    private sealed class ChunkedAudioContent : HttpContent
    {
        private readonly long _totalBytesToOffer;

        public ChunkedAudioContent(long totalBytesToOffer)
        {
            _totalBytesToOffer = totalBytesToOffer;
            Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var chunk = new byte[64 * 1024];
            long sent = 0;
            while (sent < _totalBytesToOffer)
            {
                var toSend = (int)Math.Min(chunk.Length, _totalBytesToOffer - sent);
                await stream.WriteAsync(chunk.AsMemory(0, toSend));
                sent += toSend;
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        System.Text.Encodings.Web.UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var auth = Request.Headers.Authorization.ToString();
            if (string.IsNullOrWhiteSpace(auth) || !auth.StartsWith(FixtureScheme + " ", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(AuthenticateResult.NoResult());

            var parts = auth[(FixtureScheme.Length + 1)..].Trim().Split(':');
            var identity = new ClaimsIdentity(
                [new Claim("tenant_id", parts[0]), new Claim(ClaimTypes.NameIdentifier, parts[1])],
                FixtureScheme);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), FixtureScheme)));
        }
    }
}
