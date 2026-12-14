#pragma warning disable CS0618 // Routing is reserved/obsolete but its validation is still covered.
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenConnect.Client.Cloud;
using Xunit;

namespace OpenConnect.Client.Tests;

public sealed class OpenConnectCloudClientTests
{
    private static readonly Regex W3CTraceparentRegex = new(
        "^00-(?!0{32}$)[0-9a-f]{32}-(?!0{16}$)[0-9a-f]{16}-[0-9a-f]{2}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex UtcMillisRegex = new(
        "^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\\.[0-9]{3}Z$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    [Fact]
    public void OpenConnectCloudOptions_Defaults_ArePrivacyFirstAndFailClosed()
    {
        var options = new OpenConnectCloudOptions();

        Assert.Null(options.Endpoint);
        Assert.Equal(CloudAuthenticationMode.ApiKey, options.Authentication);
        Assert.Null(options.ApiKey);
        Assert.True(options.RequirePrivacyEgressApproval);
        Assert.False(options.AllowInsecureLoopbackHttp);
        Assert.Equal(TimeSpan.FromSeconds(30), options.RequestTimeout);
        Assert.Equal(CloudRoutingMode.LocalOnly, options.Routing.Default);
        Assert.Equal(CloudRoutingMode.LocalOnly, options.Routing.LiveUI);
        Assert.Equal(CloudRoutingMode.LocalOnly, options.Routing.Security);
        Assert.Equal(CloudRoutingMode.LocalOnly, options.Routing.Inference);
        Assert.Equal(CloudRoutingMode.LocalOnly, options.Routing.Voice);
    }

    [Fact]
    public void OpenConnectCloudOptions_Validate_EnforcesHttpsLoopbackAndUriSanitation()
    {
        // Rejects missing endpoint
        Assert.Throws<ArgumentException>(() => new OpenConnectCloudOptions { ApiKey = "oc_test_key" }.Validate());

        // Rejects non-HTTPS by default (even loopback)
        Assert.Throws<ArgumentException>(() => new OpenConnectCloudOptions
        {
            Endpoint = new Uri("http://127.0.0.1:8080"),
            ApiKey = "oc_test_key",
        }.Validate());

        // Rejects non-loopback HTTP even when AllowInsecureLoopbackHttp is true
        Assert.Throws<ArgumentException>(() => new OpenConnectCloudOptions
        {
            Endpoint = new Uri("http://cloud.example.test"),
            AllowInsecureLoopbackHttp = true,
            ApiKey = "oc_test_key",
        }.Validate());

        // Allows loopback HTTP when AllowInsecureLoopbackHttp is true
        var loopbackOptions = new OpenConnectCloudOptions
        {
            Endpoint = new Uri("http://127.0.0.1:8080"),
            AllowInsecureLoopbackHttp = true,
            ApiKey = "oc_test_key",
        };
        loopbackOptions.Validate();

        // Rejects UserInfo, Query, and Fragment
        Assert.Throws<ArgumentException>(() => new OpenConnectCloudOptions
        {
            Endpoint = new Uri("https://user:pass@cloud.example.test"),
            ApiKey = "oc_test_key",
        }.Validate());

        Assert.Throws<ArgumentException>(() => new OpenConnectCloudOptions
        {
            Endpoint = new Uri("https://cloud.example.test?foo=bar"),
            ApiKey = "oc_test_key",
        }.Validate());

        Assert.Throws<ArgumentException>(() => new OpenConnectCloudOptions
        {
            Endpoint = new Uri("https://cloud.example.test#section"),
            ApiKey = "oc_test_key",
        }.Validate());
    }

    [Fact]
    public void OpenConnectCloudOptions_Validate_RejectsBadApiKeyWithoutLeakingSecret_AndValidatesTimeoutAndEnums()
    {
        const string secretWithSpace = "oc_live_super_secret_token_with space";
        var ex = Assert.Throws<ArgumentException>(() => new OpenConnectCloudOptions
        {
            Endpoint = new Uri("https://cloud.example.test"),
            ApiKey = secretWithSpace,
        }.Validate());

        Assert.DoesNotContain(secretWithSpace, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("super_secret", ex.Message, StringComparison.Ordinal);

        // WorkloadCredential allows null ApiKey
        var workloadOptions = new OpenConnectCloudOptions
        {
            Endpoint = new Uri("https://cloud.example.test"),
            Authentication = CloudAuthenticationMode.WorkloadCredential,
            ApiKey = null,
        };
        workloadOptions.Validate();

        // All 7 CloudRoutingMode values are valid
        var routingModes = new[]
        {
            CloudRoutingMode.CloudOnly,
            CloudRoutingMode.LocalOnly,
            CloudRoutingMode.Hybrid,
            CloudRoutingMode.Automatic,
            CloudRoutingMode.CloudFirst,
            CloudRoutingMode.BrowserThenCloud,
            CloudRoutingMode.LocalFirst,
        };
        foreach (var mode in routingModes)
        {
            workloadOptions.Routing.Default = mode;
            workloadOptions.Routing.LiveUI = mode;
            workloadOptions.Routing.Security = mode;
            workloadOptions.Routing.Inference = mode;
            workloadOptions.Routing.Voice = mode;
            workloadOptions.Validate();
        }

        // Invalid timeout
        Assert.Throws<ArgumentOutOfRangeException>(() => new OpenConnectCloudOptions
        {
            Endpoint = new Uri("https://cloud.example.test"),
            ApiKey = "oc_test_key",
            RequestTimeout = TimeSpan.Zero,
        }.Validate());

        Assert.Throws<ArgumentOutOfRangeException>(() => new OpenConnectCloudOptions
        {
            Endpoint = new Uri("https://cloud.example.test"),
            ApiKey = "oc_test_key",
            RequestTimeout = TimeSpan.FromMinutes(6),
        }.Validate());

        // Invalid enum value
        Assert.Throws<ArgumentOutOfRangeException>(() => new OpenConnectCloudOptions
        {
            Endpoint = new Uri("https://cloud.example.test"),
            ApiKey = "oc_test_key",
            Authentication = (CloudAuthenticationMode)99,
        }.Validate());
    }

    [Fact]
    public async Task Client_SendsBearerAcceptAndW3CTraceparent_GeneratingOneWhenActivityIsNull()
    {
        const string apiKey = "oc_live_test_key_987654";
        HttpRequestMessage? captured = null;

        var handler = new StubHttpMessageHandler((request, _) =>
        {
            captured = request;
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{"status":"ready","capabilities":["inference.chat","classification.classify"]}"""));
        });

        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://cloud.example.test/") };
        var client = new OpenConnectCloudClient(httpClient, Options.Create(new OpenConnectCloudOptions
        {
            Endpoint = new Uri("https://cloud.example.test"),
            ApiKey = apiKey,
        }));

        var previous = Activity.Current;
        Activity.Current = null;
        try
        {
            var readiness = await client.GetHealthReadyAsync();
            Assert.Equal("ready", readiness.Status);
            Assert.Equal(2, readiness.Capabilities.Count);
        }
        finally
        {
            Activity.Current = previous;
        }

        Assert.NotNull(captured);
        Assert.Equal(HttpMethod.Get, captured!.Method);
        Assert.Equal("/cloud/v1/health/ready", captured.RequestUri!.AbsolutePath);
        Assert.Equal("Bearer", captured.Headers.Authorization?.Scheme);
        Assert.Equal(apiKey, captured.Headers.Authorization?.Parameter);
        Assert.Contains(captured.Headers.Accept, h => h.MediaType == "application/json");
        Assert.True(captured.Headers.TryGetValues("traceparent", out var traceValues));
        var traceparent = Assert.Single(traceValues);
        Assert.Matches(W3CTraceparentRegex, traceparent);
    }

    [Fact]
    public async Task Client_PropagatesActiveW3CActivityTraceparent()
    {
        string? capturedTraceparent = null;
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            capturedTraceparent = request.Headers.GetValues("traceparent").Single();
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, """{"status":"ready","capabilities":[]}"""));
        });

        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://cloud.example.test/") };
        var client = new OpenConnectCloudClient(httpClient, Options.Create(new OpenConnectCloudOptions
        {
            Endpoint = new Uri("https://cloud.example.test"),
            Authentication = CloudAuthenticationMode.WorkloadCredential,
        }), egressApproval: null, new StubCredentialProvider("wl_token_1"));

        using var activity = new Activity("cloud.test");
        activity.SetIdFormat(ActivityIdFormat.W3C);
        activity.Start();
        try
        {
            await client.GetHealthReadyAsync();
            Assert.Equal(activity.Id, capturedTraceparent);
        }
        finally
        {
            activity.Stop();
        }
    }

    [Fact]
    public async Task Client_ParsesSection8ProblemDetails_PreservingCodeTraceIdRetryable_WithoutLeakingApiKey()
    {
        const string secretKey = "oc_live_never_leak_this_secret_value";
        const string traceId = "4bf92f3577b34da6a3ce929d0e0e4736";

        var handler = new StubHttpMessageHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(
                    $$"""{"type":"about:blank","title":"Quota exceeded","status":429,"code":"quota_exceeded","traceId":"{{traceId}}","retryable":true,"detail":"Daily token budget reached"}""",
                    Encoding.UTF8,
                    "application/problem+json"),
            };
            response.Headers.TryAddWithoutValidation("x-trace-id", traceId);
            return Task.FromResult(response);
        });

        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://cloud.example.test/") };
        var client = new OpenConnectCloudClient(httpClient, Options.Create(new OpenConnectCloudOptions
        {
            Endpoint = new Uri("https://cloud.example.test"),
            ApiKey = secretKey,
        }));

        var ex = await Assert.ThrowsAsync<OpenConnectCloudException>(() => client.GetCapabilitiesAsync());

        Assert.Equal(HttpStatusCode.TooManyRequests, ex.StatusCode);
        Assert.Equal(429, ex.StatusCodeValue);
        Assert.Equal("quota_exceeded", ex.Code);
        Assert.Equal("Quota exceeded", ex.Title);
        Assert.Equal(traceId, ex.TraceId);
        Assert.True(ex.Retryable);
        Assert.Equal("Daily token budget reached", ex.Detail);
        Assert.NotNull(ex.Problem);
        Assert.DoesNotContain(secretKey, ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(secretKey, ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Client_HandlesNonJsonErrorResponse_SafelyWithoutLeakingRawBodyOrApiKey()
    {
        const string secretKey = "oc_live_secret_do_not_leak";
        const string rawUpstreamBody = "INTERNAL_STACK_TRACE_AND_DB_DSN=postgres://admin:secret@internal";
        const string headerTraceId = "abcdef0123456789abcdef0123456789";

        var handler = new StubHttpMessageHandler((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent(rawUpstreamBody, Encoding.UTF8, "text/plain"),
            };
            response.Headers.TryAddWithoutValidation("x-trace-id", headerTraceId);
            return Task.FromResult(response);
        });

        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://cloud.example.test/") };
        var client = new OpenConnectCloudClient(httpClient, Options.Create(new OpenConnectCloudOptions
        {
            Endpoint = new Uri("https://cloud.example.test"),
            ApiKey = secretKey,
        }));

        var ex = await Assert.ThrowsAsync<OpenConnectCloudException>(() => client.GetHealthReadyAsync());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, ex.StatusCode);
        Assert.Equal("capability_unavailable", ex.Code);
        Assert.Equal(headerTraceId, ex.TraceId);
        Assert.False(ex.Retryable);
        Assert.DoesNotContain(secretKey, ex.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("INTERNAL_STACK_TRACE", ex.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Client_TypedCapabilityMethods_SendValidEnvelopesAndDeserializeResponses()
    {
        var requests = new Dictionary<string, string>(StringComparer.Ordinal);
        var audioBytes = new byte[] { 0x52, 0x49, 0x46, 0x46, 0x01, 0x02, 0x03, 0x04 };
        var audioBase64 = Convert.ToBase64String(audioBytes);

        var handler = new StubHttpMessageHandler(async (request, ct) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var body = request.Content is not null ? await request.Content.ReadAsStringAsync(ct) : string.Empty;
            requests[path] = body;

            return path switch
            {
                "/cloud/v1/capabilities" => JsonResponse(
                    HttpStatusCode.OK,
                    """{"traceId":"11111111111111111111111111111111","capabilities":[{"id":"inference.chat","status":"available","streamingSupported":false},{"id":"voice.synthesize","status":"unavailable","streamingSupported":false}]}""",
                    "11111111111111111111111111111111"),
                "/cloud/v1/classification" => JsonResponse(
                    HttpStatusCode.OK,
                    """{"schemaVersion":"openconnect.cloud.classification.result/v1","requestId":"11111111-1111-1111-1111-111111111111","traceId":"22222222222222222222222222222222","result":{"labels":["safe"],"scores":{"safe":0.99},"abstained":false,"modelRevision":"rev-1","labelSetVersion":"v1"}}"""),
                "/cloud/v1/inference/chat" => JsonResponse(
                    HttpStatusCode.OK,
                    """{"schemaVersion":"openconnect.cloud.inference.result/v1","requestId":"11111111-1111-1111-1111-111111111111","modelId":"qwen3-4b","traceId":"33333333333333333333333333333333","output":"Hello from cloud","usage":{"inputTokens":12,"outputTokens":4}}"""),
                "/cloud/v1/liveui/plan" => JsonResponse(
                    HttpStatusCode.OK,
                    """{"schemaVersion":"openconnect.cloud.liveui.result/v1","requestId":"11111111-1111-1111-1111-111111111111","traceId":"44444444444444444444444444444444","provider":"deterministic","plan":{"schemaVersion":"1.0","actions":[{"type":"activate","target":"btn-save"}]}}"""),
                "/cloud/v1/voice/synthesis" => JsonResponse(
                    HttpStatusCode.OK,
                    $$$"""{"schemaVersion":"openconnect.cloud.voice-synthesis.result/v1","requestId":"11111111-1111-1111-1111-111111111111","traceId":"55555555555555555555555555555555","result":{"format":"wav","sampleRateHz":24000,"channels":1,"voiceId":"af_heart","locale":"en-US","audioBase64":"{{{audioBase64}}}"}}"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            };
        });

        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://cloud.example.test/") };
        var client = new OpenConnectCloudClient(httpClient, Options.Create(new OpenConnectCloudOptions
        {
            Endpoint = new Uri("https://cloud.example.test"),
            ApiKey = "oc_live_valid_key",
            RequirePrivacyEgressApproval = false,
        }));

        var caps = await client.GetCapabilitiesAsync();
        Assert.Equal("11111111111111111111111111111111", caps.TraceId);
        Assert.Equal(2, caps.Capabilities.Count);
        Assert.Equal("available", caps.Capabilities[0].Status);

        var classify = await client.ClassifyAsync(new CloudClassificationRequest(new CloudClassificationInput(Text: "hello world")));
        Assert.Equal("safe", Assert.Single(classify.Result.Labels));
        using (var doc = JsonDocument.Parse(requests["/cloud/v1/classification"]))
        {
            Assert.Equal("openconnect.cloud.classification/v2", doc.RootElement.GetProperty("schemaVersion").GetString());
            Assert.Equal("classification.classify", doc.RootElement.GetProperty("capability").GetString());
            Assert.Matches(UtcMillisRegex, doc.RootElement.GetProperty("expiresAt").GetString()!);
            Assert.False(doc.RootElement.GetProperty("input").TryGetProperty("inputRef", out _));
        }

        var chat = await client.ChatAsync(new CloudChatRequest(
            "qwen3-4b",
            new CloudChatInput([new CloudChatMessage("user", "Hi")], MaxTokens: 128, Stream: false),
            RequestId: "11111111-1111-1111-1111-111111111111"));
        Assert.Equal("Hello from cloud", chat.Output);
        Assert.Equal(12, chat.Usage.InputTokens);

        var plan = await client.PlanLiveUIAsync(new CloudLiveUIPlanRequest(
            new CloudLiveUIPlanInput(
                "1.0",
                "Click save",
                new CloudLiveUIContext("/settings", [new CloudLiveUIAvailableAction("btn-save", "activate", "Save")]),
                new CloudLiveUIGenerationOptions(MaxActions: 4, MaxOutputTokens: 128))));
        Assert.Equal("deterministic", plan.Provider);
        Assert.Equal("btn-save", Assert.Single(plan.Plan.Actions).Target);

        var speech = await client.SynthesizeSpeechAsync(new CloudSpeechSynthesisRequest(
            new CloudSpeechSynthesisInput("Hello OpenConnect", VoiceId: "af_heart", Locale: "en-US", Format: "wav")));
        Assert.Equal(24_000, speech.Result.SampleRateHz);
        Assert.Equal(audioBytes, speech.Result.GetAudioBytes());
    }

    [Fact]
    public void AddOpenConnectCloud_IsIsolatedFromAddOpenConnectClient_AndValidatesOptions()
    {
        var services = new ServiceCollection();

        services.AddOpenConnectClient(o =>
        {
            o.ApiBaseAddress = new Uri("https://app.example.test/openconnect/v1");
            o.Authentication = ClientAuthenticationMode.Host;
        });

        services.AddOpenConnectCloud(o =>
        {
            o.Endpoint = new Uri("https://cloud.example.test");
            o.Authentication = CloudAuthenticationMode.ApiKey;
            o.ApiKey = "oc_live_isolated_key";
            o.Routing.Inference = CloudRoutingMode.CloudFirst;
            o.Routing.Voice = CloudRoutingMode.Hybrid;
        });

        using var provider = services.BuildServiceProvider();

        var appOptions = provider.GetRequiredService<OpenConnectClientOptions>();
        var appClient = provider.GetRequiredService<IOpenConnectClient>();
        var cloudOptions = provider.GetRequiredService<IOptions<OpenConnectCloudOptions>>().Value;
        var cloudClient = provider.GetRequiredService<IOpenConnectCloudClient>();

        Assert.NotNull(appClient);
        Assert.NotNull(cloudClient);
        Assert.Equal(new Uri("https://app.example.test/openconnect/v1"), appOptions.ApiBaseAddress);
        Assert.Equal(new Uri("https://cloud.example.test"), cloudOptions.Endpoint);
        Assert.Equal(CloudRoutingMode.CloudFirst, cloudOptions.Routing.Inference);
        Assert.Equal(CloudRoutingMode.Hybrid, cloudOptions.Routing.Voice);
    }

    [Fact]
    public void AddOpenConnectCloud_InvalidOptions_FailsOptionsValidationWithoutLeakingApiKey()
    {
        const string secretKey = "oc_live_secret_must_not_leak";
        var services = new ServiceCollection();

        services.AddOpenConnectCloud(o =>
        {
            o.Endpoint = new Uri("http://insecure.example.test");
            o.ApiKey = secretKey;
        });

        using var provider = services.BuildServiceProvider();
        var ex = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<OpenConnectCloudOptions>>().Value);

        Assert.DoesNotContain(secretKey, ex.Message, StringComparison.Ordinal);
    }

    private static readonly CloudChatRequest SampleChat = new("qwen3-4b", new CloudChatInput([new CloudChatMessage("user", "secret prompt")]),
        RequestId: "11111111-1111-1111-1111-111111111111");
    private const string ChatOk = """{"schemaVersion":"openconnect.cloud.inference.result/v1","requestId":"11111111-1111-1111-1111-111111111111","modelId":"qwen3-4b","traceId":"33333333333333333333333333333333","output":"ok","usage":{"inputTokens":1,"outputTokens":1}}""";

    private static (OpenConnectCloudClient Client, Func<int> Count, Func<HttpRequestMessage?> Last) CreateTracked(
        OpenConnectCloudOptions options,
        IOpenConnectCloudEgressApproval? approval = null,
        IOpenConnectCloudCredentialProvider? credentials = null)
    {
        var count = 0;
        HttpRequestMessage? last = null;
        var handler = new StubHttpMessageHandler((request, _) =>
        {
            count++;
            last = request;
            return Task.FromResult(JsonResponse(HttpStatusCode.OK, ChatOk));
        });
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://cloud.example.test/") };
        return (new OpenConnectCloudClient(httpClient, Options.Create(options), approval, credentials), () => count, () => last);
    }

    private static OpenConnectCloudOptions ApiKeyOptions(bool requireApproval = true) => new()
    {
        Endpoint = new Uri("https://cloud.example.test"),
        ApiKey = "oc_live_valid_key",
        RequirePrivacyEgressApproval = requireApproval,
    };

    [Fact]
    public async Task ContentBearingCalls_WithoutApproval_FailClosedBeforeAnyHttpRequest()
    {
        var (client, count, _) = CreateTracked(ApiKeyOptions());

        var chat = await Assert.ThrowsAsync<OpenConnectCloudException>(() => client.ChatAsync(SampleChat));
        Assert.Equal("egress_approval_required", chat.Code);
        Assert.DoesNotContain("secret prompt", chat.ToString(), StringComparison.Ordinal);

        await Assert.ThrowsAsync<OpenConnectCloudException>(() =>
            client.ClassifyAsync(new CloudClassificationRequest(new CloudClassificationInput(Text: "hello"))));
        await Assert.ThrowsAsync<OpenConnectCloudException>(() => client.SynthesizeSpeechAsync(new CloudSpeechSynthesisRequest(
            new CloudSpeechSynthesisInput("Hello", VoiceId: "af_heart", Locale: "en-US", Format: "wav"))));
        await Assert.ThrowsAsync<OpenConnectCloudException>(() => client.PlanLiveUIAsync(new CloudLiveUIPlanRequest(
            new CloudLiveUIPlanInput(
                "1.0",
                "Click save",
                new CloudLiveUIContext("/settings", [new CloudLiveUIAvailableAction("btn-save", "activate", "Save")]),
                new CloudLiveUIGenerationOptions(MaxActions: 4, MaxOutputTokens: 128)))));
        await Assert.ThrowsAsync<OpenConnectCloudException>(async () =>
        {
            await foreach (var _ in client.StreamChatAsync(SampleChat))
            {
            }
        });

        Assert.Equal(0, count());
    }

    [Fact]
    public async Task ContentBearingCalls_DeniedOrFailingApproval_FailClosedBeforeAnyHttpRequest()
    {
        var denied = CreateTracked(ApiKeyOptions(), new StubApproval(_ => ValueTask.FromResult(false)));
        var deniedEx = await Assert.ThrowsAsync<OpenConnectCloudException>(() => denied.Client.ChatAsync(SampleChat));
        Assert.Equal("egress_approval_denied", deniedEx.Code);
        Assert.Equal(0, denied.Count());

        var failing = CreateTracked(ApiKeyOptions(), new StubApproval(_ => throw new InvalidOperationException("boom with secret prompt")));
        var failingEx = await Assert.ThrowsAsync<OpenConnectCloudException>(() => failing.Client.ChatAsync(SampleChat));
        Assert.Equal("egress_approval_failed", failingEx.Code);
        Assert.DoesNotContain("secret prompt", failingEx.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, failing.Count());
    }

    [Fact]
    public async Task ContentBearingCalls_WithApprovalOrExplicitOptOut_SendRequest()
    {
        CloudEgressRequest? seen = null;
        var approved = CreateTracked(ApiKeyOptions(), new StubApproval(r =>
        {
            seen = r;
            return ValueTask.FromResult(true);
        }));
        Assert.Equal("ok", (await approved.Client.ChatAsync(SampleChat)).Output);
        Assert.Equal(1, approved.Count());
        Assert.Equal("inference.chat", seen!.Capability);
        Assert.Equal(new Uri("https://cloud.example.test/"), seen.Endpoint);

        var optOut = CreateTracked(ApiKeyOptions(requireApproval: false));
        Assert.Equal("ok", (await optOut.Client.ChatAsync(SampleChat)).Output);
        Assert.Equal(1, optOut.Count());
    }

    [Fact]
    public async Task Approval_ReceivesEffectiveHttpClientBaseAddressWhenDifferentFromOptions()
    {
        CloudEgressRequest? seen = null;
        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(JsonResponse(HttpStatusCode.OK, ChatOk)));
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://effective-gateway.example.test/") };
        var client = new OpenConnectCloudClient(
            httpClient,
            Options.Create(ApiKeyOptions()),
            new StubApproval(r =>
            {
                seen = r;
                return ValueTask.FromResult(true);
            }));

        Assert.Equal("ok", (await client.ChatAsync(SampleChat)).Output);
        Assert.Equal(new Uri("https://effective-gateway.example.test/"), seen!.Endpoint);
    }

    [Fact]
    public async Task UnrequestedOperationCanceledException_FailsClosedForApprovalAndCredentials()
    {
        var (approvalClient, approvalCount, _) = CreateTracked(
            ApiKeyOptions(),
            new StubApproval(_ => ValueTask.FromException<bool>(new OperationCanceledException("internal timeout"))));
        var approvalEx = await Assert.ThrowsAsync<OpenConnectCloudException>(() => approvalClient.ChatAsync(SampleChat));
        Assert.Equal("egress_approval_failed", approvalEx.Code);
        Assert.Equal(0, approvalCount());

        var workloadOptions = new OpenConnectCloudOptions
        {
            Endpoint = new Uri("https://cloud.example.test"),
            Authentication = CloudAuthenticationMode.WorkloadCredential,
            RequirePrivacyEgressApproval = false,
        };
        var (credClient, credCount, _) = CreateTracked(
            workloadOptions,
            credentials: new StubCredentialProvider(() => throw new OperationCanceledException("internal timeout")));
        var credEx = await Assert.ThrowsAsync<OpenConnectCloudException>(() => credClient.ChatAsync(SampleChat));
        Assert.Equal("credential_unavailable", credEx.Code);
        Assert.Equal(0, credCount());
    }

    [Fact]
    public async Task NonContentCalls_DoNotRequireApproval()
    {
        var (client, count, _) = CreateTracked(ApiKeyOptions());
        await client.GetHealthReadyAsync();
        Assert.Equal(1, count());
    }

    [Fact]
    public async Task Approval_HonorsCancellationWithoutSendingRequest()
    {
        var (client, count, _) = CreateTracked(ApiKeyOptions(), new StubApproval(_ => ValueTask.FromResult(true)));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ChatAsync(SampleChat, cts.Token));
        Assert.Equal(0, count());
    }

    [Fact]
    public async Task WorkloadCredential_AttachesBearerFromProvider_AndRejectsMissingOrInvalidTokens()
    {
        var options = new OpenConnectCloudOptions
        {
            Endpoint = new Uri("https://cloud.example.test"),
            Authentication = CloudAuthenticationMode.WorkloadCredential,
            RequirePrivacyEgressApproval = false,
        };

        var ctorEx = Assert.Throws<ArgumentException>(() => CreateTracked(options));
        Assert.Contains("IOpenConnectCloudCredentialProvider", ctorEx.Message, StringComparison.Ordinal);

        var ok = CreateTracked(options, credentials: new StubCredentialProvider("wl_token_abc"));
        await ok.Client.ChatAsync(SampleChat);
        Assert.Equal("Bearer", ok.Last()!.Headers.Authorization?.Scheme);
        Assert.Equal("wl_token_abc", ok.Last()!.Headers.Authorization?.Parameter);
        Assert.DoesNotContain("wl_token_abc", ok.Last()!.RequestUri!.ToString(), StringComparison.Ordinal);

        const string badToken = "bad token with spaces";
        var bad = CreateTracked(options, credentials: new StubCredentialProvider(badToken));
        var badEx = await Assert.ThrowsAsync<OpenConnectCloudException>(() => bad.Client.ChatAsync(SampleChat));
        Assert.Equal("credential_invalid", badEx.Code);
        Assert.DoesNotContain(badToken, badEx.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, bad.Count());

        var throwing = CreateTracked(options, credentials: new StubCredentialProvider(() => throw new InvalidOperationException("leak wl_secret")));
        var throwEx = await Assert.ThrowsAsync<OpenConnectCloudException>(() => throwing.Client.ChatAsync(SampleChat));
        Assert.Equal("credential_unavailable", throwEx.Code);
        Assert.DoesNotContain("wl_secret", throwEx.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, throwing.Count());
    }

    [Fact]
    public void AddOpenConnectCloud_WorkloadCredentialWithoutProvider_FailsValidation_AndWithProviderResolvesClient()
    {
        var missing = new ServiceCollection();
        missing.AddOpenConnectCloud(o =>
        {
            o.Endpoint = new Uri("https://cloud.example.test");
            o.Authentication = CloudAuthenticationMode.WorkloadCredential;
        });
        using (var provider = missing.BuildServiceProvider())
        {
            Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<OpenConnectCloudOptions>>().Value);
        }

        var services = new ServiceCollection();
        services.AddOpenConnectCloud(o =>
        {
            o.Endpoint = new Uri("https://cloud.example.test");
            o.Authentication = CloudAuthenticationMode.WorkloadCredential;
        });
        services.AddOpenConnectCloudWorkloadCredential(_ => ValueTask.FromResult("wl_token_di"));
        services.AddOpenConnectCloudEgressApproval((_, _) => ValueTask.FromResult(true));
        using var good = services.BuildServiceProvider();
        Assert.NotNull(good.GetRequiredService<IOpenConnectCloudClient>());
    }

    private sealed class StubApproval(Func<CloudEgressRequest, ValueTask<bool>> approve) : IOpenConnectCloudEgressApproval
    {
        public ValueTask<bool> ApproveAsync(CloudEgressRequest request, CancellationToken cancellationToken) => approve(request);
    }

    private sealed class StubCredentialProvider : IOpenConnectCloudCredentialProvider
    {
        private readonly Func<string> _token;
        public StubCredentialProvider(string token) => _token = () => token;
        public StubCredentialProvider(Func<string> token) => _token = token;
        public ValueTask<string> GetTokenAsync(CancellationToken cancellationToken) => ValueTask.FromResult(_token());
    }

    [Fact]
    public async Task GetCapabilitiesAsync_ContractShapedPayload_ReturnsAllEntries()
    {
        // Arrange: gateway emits { id, status, streamingSupported } per CapabilityStatus contract
        const string traceId = "aabbccddeeff00112233445566778899";
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            var response = JsonResponse(
                HttpStatusCode.OK,
                $$"""{"traceId":"{{traceId}}","capabilities":[{"id":"inference.chat","status":"available","streamingSupported":true},{"id":"voice.synthesize","status":"unavailable","streamingSupported":false},{"id":"classification.classify","status":"available","streamingSupported":false}]}""",
                traceId);
            return Task.FromResult(response);
        });

        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://cloud.example.test/") };
        var client = new OpenConnectCloudClient(httpClient, Options.Create(new OpenConnectCloudOptions
        {
            Endpoint = new Uri("https://cloud.example.test"),
            Authentication = CloudAuthenticationMode.WorkloadCredential,
        }), credentialProvider: new StubCredentialProvider("test_token"));

        // Act
        var result = await client.GetCapabilitiesAsync();

        // Assert: all three entries parsed, none dropped
        Assert.Equal(3, result.Capabilities.Count);
        var chat = result.Capabilities.Single(c => c.Capability == "inference.chat");
        Assert.Equal("available", chat.Status);
        Assert.True(chat.StreamingSupported);
        var voice = result.Capabilities.Single(c => c.Capability == "voice.synthesize");
        Assert.Equal("unavailable", voice.Status);
        Assert.False(voice.StreamingSupported);
        var classify = result.Capabilities.Single(c => c.Capability == "classification.classify");
        Assert.Equal("available", classify.Status);
        Assert.Equal(traceId, result.TraceId);
    }

    [Fact]
    public async Task GetCapabilitiesAsync_LegacyAliasPayload_StillParses()
    {
        // Backward-compat: "capability" and "name" keys still accepted
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            var response = JsonResponse(
                HttpStatusCode.OK,
                """{"traceId":"00000000000000000000000000000001","capabilities":[{"capability":"inference.chat","status":"available","streamingSupported":false},{"name":"voice.synthesize","status":"unavailable","streamingSupported":false}]}""");
            return Task.FromResult(response);
        });

        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://cloud.example.test/") };
        var client = new OpenConnectCloudClient(httpClient, Options.Create(new OpenConnectCloudOptions
        {
            Endpoint = new Uri("https://cloud.example.test"),
            Authentication = CloudAuthenticationMode.WorkloadCredential,
        }), credentialProvider: new StubCredentialProvider("test_token"));

        var result = await client.GetCapabilitiesAsync();

        Assert.Equal(2, result.Capabilities.Count);
        Assert.Equal("inference.chat", result.Capabilities[0].Capability);
        Assert.Equal("voice.synthesize", result.Capabilities[1].Capability);
    }

    [Fact]
    public async Task GetCapabilitiesAsync_MalformedEntryWithNoIdentifier_IsSkipped()
    {
        // Entries with no id/capability/name are silently skipped; valid entries still returned
        var handler = new StubHttpMessageHandler((_, _) =>
        {
            var response = JsonResponse(
                HttpStatusCode.OK,
                """{"traceId":"00000000000000000000000000000002","capabilities":[{"status":"available","streamingSupported":false},{"id":"inference.chat","status":"available","streamingSupported":false}]}""");
            return Task.FromResult(response);
        });

        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://cloud.example.test/") };
        var client = new OpenConnectCloudClient(httpClient, Options.Create(new OpenConnectCloudOptions
        {
            Endpoint = new Uri("https://cloud.example.test"),
            Authentication = CloudAuthenticationMode.WorkloadCredential,
        }), credentialProvider: new StubCredentialProvider("test_token"));

        var result = await client.GetCapabilitiesAsync();

        // The entry without an identifier key is skipped; the valid entry is returned
        var single = Assert.Single(result.Capabilities);
        Assert.Equal("inference.chat", single.Capability);
    }

    [Fact]
    public async Task GetCapabilitiesAsync_MatchesOpenApiCapabilityStatusSchemaAndGatewayShape()
    {
        var repoRoot = FindRepositoryRoot();
        var openApiYaml = File.ReadAllText(Path.Combine(repoRoot, "contracts", "openapi", "openconnect-cloud.v1.yaml"));
        var gatewayJs = File.ReadAllText(Path.Combine(repoRoot, "cloud", "gateway", "gateway.mjs"));

        var capabilityStatusMatch = Regex.Match(
            openApiYaml,
            @"(?ms)^(?<indent>[ ]+)CapabilityStatus:\r?\n(?<body>.*?)(?=^\k<indent>[A-Za-z0-9_]+:|\z)");
        Assert.True(capabilityStatusMatch.Success, "CapabilityStatus schema not found in OpenAPI contract.");
        var capabilityStatusBlock = capabilityStatusMatch.Groups["body"].Value;

        var requiredKeys = ParseYamlStringList(capabilityStatusBlock, "required");
        Assert.Equal(new[] { "id", "status", "streamingSupported" }, requiredKeys);

        var idBlockMatch = Regex.Match(
            capabilityStatusBlock,
            @"(?ms)^(?<indent>[ ]+)id:\r?\n(?<body>.*?)(?=^\k<indent>[A-Za-z0-9_]+:|\z)");
        Assert.True(idBlockMatch.Success, "CapabilityStatus.properties.id not found in OpenAPI contract.");

        var capabilityIds = ParseYamlStringList(idBlockMatch.Groups["body"].Value, "enum");
        Assert.NotEmpty(capabilityIds);
        Assert.Contains("inference.chat", capabilityIds);

        var buildFnMatch = Regex.Match(
            gatewayJs,
            @"(?ms)function\s+buildCapabilityStatus\b.*?\r?\n\}");
        Assert.True(buildFnMatch.Success, "buildCapabilityStatus function not found in gateway.mjs.");

        var emittedObjectMatch = Regex.Match(
            buildFnMatch.Value,
            @"\{\s*id\s*(?:,|:)[^}]*status\s*:[^}]*streamingSupported\s*:[^}]*\}",
            RegexOptions.CultureInvariant);
        Assert.True(emittedObjectMatch.Success, "buildCapabilityStatus object shape does not match CapabilityStatus contract.");
        foreach (var requiredKey in requiredKeys)
        {
            Assert.Contains(requiredKey, emittedObjectMatch.Value, StringComparison.Ordinal);
        }

        var gatewayCapsMatch = Regex.Match(
            gatewayJs,
            @"(?s)const\s+logicalCapabilities\s*=\s*\[(?<items>.*?)\]",
            RegexOptions.CultureInvariant);
        Assert.True(gatewayCapsMatch.Success, "logicalCapabilities not found in gateway.mjs.");
        var gatewayCapIds = Regex.Matches(gatewayCapsMatch.Groups["items"].Value, "'([^']+)'|\"([^\"]+)\"")
            .Select(static m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value)
            .ToArray();
        Assert.NotEmpty(gatewayCapIds);
        foreach (var gatewayCapId in gatewayCapIds)
        {
            Assert.Contains(gatewayCapId, capabilityIds);
        }

        const string traceId = "00000000000000000000000000000099";
        var capabilitiesJson = string.Join(
            ",",
            capabilityIds.Select((id, index) =>
            {
                var status = index % 2 == 0 ? "available" : "unavailable";
                return $$"""{"{{requiredKeys[0]}}":"{{id}}","{{requiredKeys[1]}}":"{{status}}","{{requiredKeys[2]}}":false}""";
            }));
        var payloadJson = $$"""{"traceId":"{{traceId}}","capabilities":[{{capabilitiesJson}}]}""";

        var handler = new StubHttpMessageHandler((_, _) => Task.FromResult(JsonResponse(HttpStatusCode.OK, payloadJson)));
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://cloud.example.test/") };
        var client = new OpenConnectCloudClient(httpClient, Options.Create(new OpenConnectCloudOptions
        {
            Endpoint = new Uri("https://cloud.example.test"),
            Authentication = CloudAuthenticationMode.WorkloadCredential,
        }), credentialProvider: new StubCredentialProvider("test_token"));

        var result = await client.GetCapabilitiesAsync();

        Assert.Equal(traceId, result.TraceId);
        Assert.Equal(capabilityIds.Length, result.Capabilities.Count);
        for (var i = 0; i < capabilityIds.Length; i++)
        {
            Assert.Equal(capabilityIds[i], result.Capabilities[i].Capability);
            Assert.Equal(i % 2 == 0 ? "available" : "unavailable", result.Capabilities[i].Status);
            Assert.False(result.Capabilities[i].StreamingSupported);
        }
    }

    private static string FindRepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "OpenConnect.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException($"Could not locate OpenConnect.slnx above '{AppContext.BaseDirectory}'.");
    }

    private static string[] ParseYamlStringList(string yamlBlock, string key)
    {
        var lines = yamlBlock.Split('\n');
        var prefix = key + ":";
        for (var i = 0; i < lines.Length; i++)
        {
            var rawLine = lines[i].TrimEnd('\r');
            var trimmed = rawLine.TrimStart();
            if (!trimmed.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var keyIndent = rawLine.Length - trimmed.Length;
            var remainder = trimmed[prefix.Length..].Trim();
            if (remainder.StartsWith('[') && remainder.EndsWith(']'))
            {
                return remainder[1..^1]
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(static s => s.Trim('\'', '"'))
                    .ToArray();
            }

            var items = new List<string>();
            for (var j = i + 1; j < lines.Length; j++)
            {
                var nextRaw = lines[j].TrimEnd('\r');
                var nextTrimmed = nextRaw.TrimStart();
                if (string.IsNullOrWhiteSpace(nextTrimmed) || nextTrimmed.StartsWith('#'))
                {
                    continue;
                }

                var nextIndent = nextRaw.Length - nextTrimmed.Length;
                if (nextIndent <= keyIndent)
                {
                    break;
                }

                if (nextTrimmed.StartsWith("- ", StringComparison.Ordinal))
                {
                    var item = nextTrimmed[2..].Trim();
                    var commentIndex = item.IndexOf(" #", StringComparison.Ordinal);
                    if (commentIndex >= 0)
                    {
                        item = item[..commentIndex].Trim();
                    }

                    items.Add(item.Trim('\'', '"'));
                }
            }

            return items.ToArray();
        }

        throw new InvalidOperationException($"YAML key '{key}' not found.");
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json, string? traceId = null)
    {
        var response = new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrWhiteSpace(traceId))
        {
            response.Headers.TryAddWithoutValidation("x-trace-id", traceId);
        }

        return response;
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }
}
