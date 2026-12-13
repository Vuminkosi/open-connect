using System.Net;
using System.Security.Claims;
using System.Text;
using Bunit;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Docs.Cloud;
using OpenConnect.Docs.Components.Pages.Cloud;
using Xunit;

namespace OpenConnect.Docs.Tests;

public sealed class CloudProviderFailoverTelemetryTests : BunitContext
{
    [Fact]
    public async Task UnconfiguredWorkers_ReportHonestUnconfiguredStatusWithZeroSyntheticMetrics()
    {
        var config = new ConfigurationBuilder().Build();
        var service = new CloudProviderFailoverTelemetryService(new HttpClient(new StubHandler(_ => throw new InvalidOperationException("Must not call HTTP when unconfigured."))), config);

        var snapshot = await service.GetSnapshotAsync(CancellationToken.None);

        Assert.Equal("unconfigured", snapshot.OverallStatus);
        Assert.Equal(0, snapshot.TotalRequests);
        Assert.Equal(0, snapshot.TotalFailures);
        Assert.Equal(0, snapshot.TotalFallbacks);
        Assert.Equal(2, snapshot.Workers.Count);
        Assert.All(snapshot.Workers, worker =>
        {
            Assert.False(worker.Configured);
            Assert.False(worker.Reachable);
            Assert.Equal("unconfigured", worker.Status);
        });
    }

    [Fact]
    public async Task ConfiguredWorkers_AggregateHealthCircuitFailureRateFallbacksAndExecutedProviders()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Workers:Inference:Endpoint"] = "https://worker-inference.internal:8080",
                ["Workers:Transcription:Endpoint"] = "https://worker-transcription.internal:8080"
            })
            .Build();

        var handler = new StubHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath.EndsWith("/internal/cloud/v1/inference/providers/stats", StringComparison.Ordinal))
            {
                return JsonResponse("""
                {
                  "primary_provider": "meta-model-api",
                  "model_id": "muse-spark-1.3-contributor",
                  "circuit_state": "closed",
                  "total_requests": 100,
                  "failed_requests": 2,
                  "fallback_count": 1,
                  "executed_provider_counts": {
                    "meta-model-api": 99,
                    "local-llama": 1
                  }
                }
                """);
            }

            if (req.RequestUri.AbsolutePath.EndsWith("/internal/v1/providers/stats", StringComparison.Ordinal))
            {
                return JsonResponse("""
                {
                  "primaryProvider": "meta-model-api",
                  "modelId": "muse-voice-transcribe-1.0",
                  "circuitState": "half_open",
                  "totalRequests": 50,
                  "failedRequests": 5,
                  "fallbackCount": 3,
                  "executedProviderCounts": {
                    "meta-model-api": 47,
                    "local-model": 3
                  }
                }
                """);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var service = new CloudProviderFailoverTelemetryService(new HttpClient(handler), config);
        var snapshot = await service.GetSnapshotAsync(CancellationToken.None);

        Assert.Equal("degraded", snapshot.OverallStatus);
        Assert.Equal(150, snapshot.TotalRequests);
        Assert.Equal(7, snapshot.TotalFailures);
        Assert.Equal(4, snapshot.TotalFallbacks);
        Assert.Equal(146, snapshot.ExecutedProviderBreakdown["meta-model-api"]);
        Assert.Equal(1, snapshot.ExecutedProviderBreakdown["local-llama"]);
        Assert.Equal(3, snapshot.ExecutedProviderBreakdown["local-model"]);

        var inference = Assert.Single(snapshot.Workers, w => w.WorkerId == "inference");
        Assert.Equal("healthy", inference.Status);
        Assert.Equal("closed", inference.CircuitState);
        Assert.Equal("muse-spark-1.3-contributor", inference.ActiveModelId);

        var transcription = Assert.Single(snapshot.Workers, w => w.WorkerId == "transcription");
        Assert.Equal("degraded", transcription.Status);
        Assert.Equal("half_open", transcription.CircuitState);
        Assert.Equal("muse-voice-transcribe-1.0", transcription.ActiveModelId);
    }

    [Fact]
    public async Task UnreachableWorker_ReportsHonestUnavailableStatus()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Workers:Inference:Endpoint"] = "https://worker-inference.internal:8080"
            })
            .Build();

        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var service = new CloudProviderFailoverTelemetryService(new HttpClient(handler), config);

        var snapshot = await service.GetSnapshotAsync(CancellationToken.None);

        Assert.Equal("unavailable", snapshot.OverallStatus);
        var inference = Assert.Single(snapshot.Workers, w => w.WorkerId == "inference");
        Assert.True(inference.Configured);
        Assert.False(inference.Reachable);
        Assert.Equal("unavailable", inference.Status);
    }

    [Fact]
    public void OverviewDashboard_RendersProviderFailoverAndHealthPanel()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Workers:Inference:Endpoint"] = "https://worker-inference.internal:8080"
            })
            .Build();

        var handler = new StubHandler(_ => JsonResponse("""
        {
          "primaryProvider": "meta-model-api",
          "modelId": "muse-spark-1.3-contributor",
          "circuitState": "closed",
          "totalRequests": 40,
          "failedRequests": 1,
          "fallbackCount": 1,
          "executedProviderCounts": { "meta-model-api": 39, "local-llama": 1 }
        }
        """));

        Services.AddSingleton<IConfiguration>(config);
        Services.AddSingleton<AuthenticationStateProvider>(new TestAuthProvider());
        Services.AddSingleton<CloudOperatorAccess>();
        Services.AddSingleton(new CloudProviderFailoverTelemetryService(new HttpClient(handler), config));

        var component = Render<Overview>();
        component.WaitForAssertion(() =>
        {
            Assert.Contains("Provider failover", component.Markup);
            Assert.Contains("muse-spark-1.3-contributor", component.Markup);
            Assert.Contains("meta-model-api: 39", component.Markup);
            Assert.Contains("Closed", component.Markup);
            Assert.Contains("Not configured", component.Markup);
        });
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class TestAuthProvider : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "user-1", ClaimValueTypes.String, "https://issuer.example")],
                "test"))));
    }
}
