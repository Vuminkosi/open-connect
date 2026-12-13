using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenConnect.Docs.Cloud;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class CloudLocalSignInEndpointTests
{
    private const string Issuer = "local:app.example.com";
    private const string ValidEmail = "user@example.com";

    [Fact]
    public async Task PostWithoutAntiforgeryReturnsBadRequestWithNoStore()
    {
        await using var app = await CreateAppAsync(new FakeStore(), new FakeHasher());
        using var client = CreateClient(app);

        using var response = await client.PostAsync("/cloud/sign-in/local",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["email"] = ValidEmail,
                ["password"] = "pw",
            }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task ExceedingTheRateLimitReturnsTooManyRequests()
    {
        await using var app = await CreateAppAsync(new FakeStore(), new FakeHasher(), permitLimit: 1);
        using var client = CreateClient(app);
        var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["email"] = ValidEmail,
            ["password"] = "pw",
        });

        using var first = await client.PostAsync("/cloud/sign-in/local", form);
        using var second = await client.PostAsync("/cloud/sign-in/local", form);

        Assert.Equal(HttpStatusCode.BadRequest, first.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, second.StatusCode);
        Assert.True(second.Headers.CacheControl?.NoStore);
    }

    [Fact]
    public async Task InvalidCredentialsReturnTheSingleGenericMessageWithoutEchoingTheEmail()
    {
        var account = Account();
        var store = new FakeStore(account);
        var hasher = new FakeHasher { VerifyResult = false };
        await using var app = await CreateAppAsync(store, hasher);
        using var client = CreateClient(app);
        var (field, token) = await GetAntiforgeryAsync(client);

        using var response = await PostAsync(client, field, token, "private.person@example.com", "wrong-password");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains(CloudLocalSignInPage.FailureMessage, html);
        Assert.DoesNotContain("private.person@example.com", html);
        Assert.Equal(1, store.FindCalls);
    }

    [Theory]
    [InlineData("//evil.example")]
    [InlineData("https://evil.example/cloud")]
    [InlineData("/cloud/sign-in?returnUrl=%2Fcloud")]
    public async Task UnsafeReturnUrlsAreReducedToCloud(string supplied)
    {
        var store = new FakeStore(Account());
        var hasher = new FakeHasher { VerifyResult = true };
        await using var app = await CreateAppAsync(store, hasher);
        using var client = CreateClient(app, allowRedirect: false);
        var (field, token) = await GetAntiforgeryAsync(client);

        using var response = await PostAsync(client, field, token, ValidEmail, "pw", supplied);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal(CloudLocalReturnUrl.Default, response.Headers.Location?.ToString());
    }

    [Theory]
    [MemberData(nameof(InvalidEmails))]
    public async Task InvalidOrOversizedEmailNeverReachesTheStoreAndStillPerformsADummyVerification(string email)
    {
        var store = new FakeStore();
        var hasher = new FakeHasher { VerifyResult = false };
        await using var app = await CreateAppAsync(store, hasher);
        using var client = CreateClient(app);
        var (field, token) = await GetAntiforgeryAsync(client);

        using var response = await PostAsync(client, field, token, email, "pw");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(0, store.FindCalls);
        Assert.Equal(1, hasher.DummyVerifications);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains(CloudLocalSignInPage.FailureMessage, html);
        Assert.DoesNotContain(email, html);
    }

    public static IEnumerable<object[]> InvalidEmails()
    {
        yield return ["not-an-email"];
        yield return [new string('a', 300) + "@example.com"];
    }

    private static CloudLocalAccountAuthSnapshot Account() =>
        new(Guid.NewGuid(), ValidEmail, "User@Example.com", "H|pw", "stamp", 0, null);

    private static Task<HttpResponseMessage> PostAsync(HttpClient client, string field, string token,
        string email, string password, string? returnUrl = null)
    {
        var values = new Dictionary<string, string>
        {
            [field] = token,
            ["email"] = email,
            ["password"] = password,
        };
        if (returnUrl is not null)
            values["returnUrl"] = returnUrl;
        return client.PostAsync("/cloud/sign-in/local", new FormUrlEncodedContent(values));
    }

    private static async Task<(string Field, string Token)> GetAntiforgeryAsync(HttpClient client)
    {
        using var document = JsonDocument.Parse(await client.GetStringAsync("/test-antiforgery"));
        var root = document.RootElement;
        return (root.GetProperty("field").GetString()!, root.GetProperty("token").GetString()!);
    }

    private static async Task<WebApplication> CreateAppAsync(FakeStore store, FakeHasher hasher, int permitLimit = 50)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddAntiforgery();
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<ICloudLocalAccountStore>(store);
        builder.Services.AddSingleton<ICloudLocalPasswordHasher>(hasher);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddScoped<CloudLocalAuthenticator>();
        builder.Services.AddSingleton<CloudLocalSignInConcurrencyGate>();
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = (context, _) =>
            {
                context.HttpContext.Response.Headers.CacheControl = "no-store";
                return ValueTask.CompletedTask;
            };
            options.AddPolicy(CloudLocalSignInEndpoints.RateLimitPolicy, context =>
                RateLimitPartition.GetFixedWindowLimiter(
                    CloudLocalSignInEndpoints.ClientPartitionKey(context),
                    _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = permitLimit,
                        Window = TimeSpan.FromMinutes(5),
                        QueueLimit = 0,
                        AutoReplenishment = true,
                    }));
        });

        var app = builder.Build();
        app.UseRateLimiter();
        app.MapGet("/test-antiforgery", (HttpContext context, IAntiforgery antiforgery) =>
        {
            var tokens = antiforgery.GetAndStoreTokens(context);
            return Results.Ok(new { field = tokens.FormFieldName, token = tokens.RequestToken });
        });
        app.MapCloudLocalSignInEndpoints(new CloudLocalIdentityOptions
        {
            Enabled = true,
            Issuer = Issuer,
            SessionMinutes = 60,
        }, oidcEnabled: false, googleEnabled: false);
        await app.StartAsync();
        return app;
    }

    private static HttpClient CreateClient(WebApplication app, bool allowRedirect = true)
    {
        var address = app.Services.GetRequiredService<IServer>().Features
            .Get<IServerAddressesFeature>()!.Addresses.Single();
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = allowRedirect,
            UseCookies = true,
            CookieContainer = new CookieContainer(),
        };
        return new HttpClient(handler)
        {
            BaseAddress = new Uri(address),
        };
    }

    private sealed class FakeHasher : ICloudLocalPasswordHasher
    {
        public bool VerifyResult { get; set; }
        public int DummyVerifications { get; private set; }

        public string Hash(string password) => "H|" + password;
        public bool Verify(string passwordHash, string password) => VerifyResult;
        public void PerformDummyVerification(string password) => DummyVerifications++;
        public void Warmup() { }
    }

    private sealed class FakeStore(CloudLocalAccountAuthSnapshot? account = null) : ICloudLocalAccountStore
    {
        public int FindCalls { get; private set; }

        public Task<CloudLocalAccountAuthSnapshot?> FindByNormalizedEmailAsync(string normalizedEmail,
            CancellationToken cancellationToken)
        {
            FindCalls++;
            return Task.FromResult(account);
        }

        public Task<bool> RecordFailureAsync(Guid accountId, int expectedFailedCount, int failedCount,
            DateTimeOffset? lockoutUntil, DateTimeOffset now, CancellationToken cancellationToken) =>
            Task.FromResult(true);

        public Task ResetFailuresAsync(Guid accountId, DateTimeOffset now, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<CloudLocalAccountSessionSnapshot?> FindSessionAsync(Guid accountId,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<CloudLocalBootstrapState> LoadBootstrapStateAsync(Guid tenantId,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<CloudLocalMembershipSnapshot?> FindMembershipAsync(Guid tenantId, string subjectIssuer,
            string subjectId, string subjectHash, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task ApplyBootstrapAsync(CloudLocalBootstrapPlan plan, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
