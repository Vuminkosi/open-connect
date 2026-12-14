using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using OpenConnect.Client.Cloud;
using Xunit;

namespace OpenConnect.Client.Tests;

public sealed class OpenConnectCloudAnalyticsAndEmbeddingsTests
{
    [Fact]
    public async Task AnalyzeAsync_sends_valid_v1_envelope_and_deserializes_response()
    {
        string? capturedPath = null;
        string? capturedBody = null;
        const string requestId = "11111111-1111-4111-8111-111111111111";
        const string traceId = "0123456789abcdef0123456789abcdef";

        var handler = new StubHandler(async (req, ct) =>
        {
            capturedPath = req.RequestUri!.AbsolutePath;
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            var responseJson = $$"""
            {
              "schemaVersion": "openconnect.cloud.analytics.result/v1",
              "requestId": "{{requestId}}",
              "traceId": "{{traceId}}",
              "result": {
                "feature": "latency_ms",
                "unit": "ms",
                "lineage": "gateway.p95",
                "sample_size": 4,
                "observed_count": 4,
                "missing_count": 0,
                "coverage": 1.0,
                "minimum": 10.0,
                "maximum": 50.0,
                "median": 12.5,
                "median_absolute_deviation": 1.5,
                "threshold": 3.5,
                "anomalies": [
                  { "index": 3, "value": 50.0, "robust_score": 16.8 }
                ],
                "warnings": [],
                "algorithm_version": "robust-mad-v1",
                "forecast": {
                  "algorithm_version": "seasonal-naive-v1",
                  "interval_seconds": 60,
                  "seasonal_period": 2,
                  "sample_size": 4,
                  "observed_count": 4,
                  "coverage": 1.0,
                  "points": [
                    { "timestamp": "2026-01-01T00:04:00.000Z", "value": 13.0, "lower": 11.0, "upper": 15.0 }
                  ],
                  "backtest": {
                    "samples": 2,
                    "mean_absolute_error": 1.2,
                    "naive_mean_absolute_error": 2.4,
                    "residual_lower": -1.5,
                    "residual_upper": 1.5
                  },
                  "warnings": ["limited_backtest_samples"]
                },
                "trend": {
                  "algorithm_version": "linear-position-v1",
                  "sample_size": 4,
                  "observed_count": 4,
                  "slope_per_sample": 12.1,
                  "warnings": ["descriptive_only_no_significance_test"]
                }
              },
              "usage": { "computeMilliseconds": 18 }
            }
            """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        });

        var client = CreateClient(handler);
        var response = await client.AnalyzeAsync(new CloudAnalyticsRequest(
            new CloudAnalyticsInput(
                Feature: "latency_ms",
                Unit: "ms",
                Lineage: "gateway.p95",
                Values: [10.0, 12.0, 13.0, 50.0],
                Threshold: 3.5,
                Forecast: new CloudAnalyticsForecastInput(
                    ["2026-01-01T00:00:00.000Z", "2026-01-01T00:01:00.000Z", "2026-01-01T00:02:00.000Z", "2026-01-01T00:03:00.000Z"],
                    IntervalSeconds: 60,
                    SeasonalPeriod: 2,
                    Horizon: 1),
                Trend: true),
            RequestId: requestId));

        Assert.Equal("/cloud/v1/analytics", capturedPath);
        Assert.NotNull(capturedBody);
        using (var sentDoc = JsonDocument.Parse(capturedBody))
        {
            Assert.Equal("openconnect.cloud.analytics/v1", sentDoc.RootElement.GetProperty("schemaVersion").GetString());
            Assert.Equal("analytics.analyze", sentDoc.RootElement.GetProperty("capability").GetString());
            Assert.Equal(requestId, sentDoc.RootElement.GetProperty("requestId").GetString());
            Assert.Equal("latency_ms", sentDoc.RootElement.GetProperty("input").GetProperty("feature").GetString());
        }

        Assert.Equal("openconnect.cloud.analytics.result/v1", response.SchemaVersion);
        Assert.Equal(requestId, response.RequestId);
        Assert.Equal(traceId, response.TraceId);
        Assert.Equal(4, response.Result.SampleSize);
        Assert.Single(response.Result.Anomalies);
        Assert.Equal(16.8, response.Result.Anomalies[0].RobustScore);
        Assert.NotNull(response.Result.Forecast);
        Assert.Equal(1.2, response.Result.Forecast!.Backtest!.MeanAbsoluteError);
        Assert.NotNull(response.Result.Trend);
        Assert.Equal(12.1, response.Result.Trend!.SlopePerSample);
        Assert.Equal(18, response.Usage.ComputeMilliseconds);
    }

    [Fact]
    public async Task EmbedKnowledgeAsync_sends_valid_v1_envelope_and_deserializes_response()
    {
        string? capturedPath = null;
        string? capturedBody = null;
        const string requestId = "22222222-2222-4222-8222-222222222222";
        const string traceId = "fedcba9876543210fedcba9876543210";
        var sha = new string('a', 64);

        var handler = new StubHandler(async (req, ct) =>
        {
            capturedPath = req.RequestUri!.AbsolutePath;
            capturedBody = await req.Content!.ReadAsStringAsync(ct);
            var responseJson = $$"""
            {
              "schemaVersion": "openconnect.cloud.knowledge-embed.result/v1",
              "requestId": "{{requestId}}",
              "traceId": "{{traceId}}",
              "result": {
                "model_id": "bge-small-en-v1.5",
                "fingerprint": "{{sha}}",
                "space_id": "{{sha}}",
                "dimension": 3,
                "items": [
                  { "vector": [0.1, 0.2, 0.3], "truncated": false, "norm": 1.0 }
                ]
              }
            }
            """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
            };
        });

        var client = CreateClient(handler);
        var response = await client.EmbedKnowledgeAsync(new CloudKnowledgeEmbedRequest(
            new CloudKnowledgeEmbedInput("passage", ["OpenConnect privacy firewall"]),
            RequestId: requestId));

        Assert.Equal("/cloud/v1/knowledge/embeddings", capturedPath);
        Assert.NotNull(capturedBody);
        using (var sentDoc = JsonDocument.Parse(capturedBody))
        {
            Assert.Equal("openconnect.cloud.knowledge-embed/v1", sentDoc.RootElement.GetProperty("schemaVersion").GetString());
            Assert.Equal("knowledge.embed", sentDoc.RootElement.GetProperty("capability").GetString());
            Assert.Equal("passage", sentDoc.RootElement.GetProperty("input").GetProperty("inputKind").GetString());
        }

        Assert.Equal("openconnect.cloud.knowledge-embed.result/v1", response.SchemaVersion);
        Assert.Equal("bge-small-en-v1.5", response.Result.ModelId);
        Assert.Equal(sha, response.Result.SpaceId);
        Assert.Equal(3, response.Result.Dimension);
        Assert.Single(response.Result.Items);
        Assert.Equal(3, response.Result.Items[0].Vector.Count);
    }

    [Fact]
    public async Task AnalyzeAsync_and_EmbedKnowledgeAsync_reject_schema_violations_before_http_call()
    {
        var calls = 0;
        var handler = new StubHandler((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        });
        var client = CreateClient(handler);

        // Analytics violations
        await Assert.ThrowsAsync<ArgumentException>(() => client.AnalyzeAsync(
            new CloudAnalyticsRequest(new CloudAnalyticsInput("", "ms", "lin", [1.0]))));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.AnalyzeAsync(
            new CloudAnalyticsRequest(new CloudAnalyticsInput("f", "ms", "lin", [double.NaN]))));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.AnalyzeAsync(
            new CloudAnalyticsRequest(new CloudAnalyticsInput("f", "ms", "lin", [1.0], Threshold: 0))));
        await Assert.ThrowsAsync<ArgumentException>(() => client.AnalyzeAsync(
            new CloudAnalyticsRequest(new CloudAnalyticsInput("f", "ms", "lin", [1.0],
                Forecast: new CloudAnalyticsForecastInput(["not-iso"], 60, 1, 1)))));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.AnalyzeAsync(
            new CloudAnalyticsRequest(new CloudAnalyticsInput("f", "ms", "lin", [1.0],
                Forecast: new CloudAnalyticsForecastInput(["2026-01-01T00:00:00.000Z"], 60, 1, 101)))));

        // Knowledge embedding violations
        await Assert.ThrowsAsync<ArgumentException>(() => client.EmbedKnowledgeAsync(
            new CloudKnowledgeEmbedRequest(new CloudKnowledgeEmbedInput("invalid", ["hello"]))));
        await Assert.ThrowsAsync<ArgumentException>(() => client.EmbedKnowledgeAsync(
            new CloudKnowledgeEmbedRequest(new CloudKnowledgeEmbedInput("query", []))));
        await Assert.ThrowsAsync<ArgumentException>(() => client.EmbedKnowledgeAsync(
            new CloudKnowledgeEmbedRequest(new CloudKnowledgeEmbedInput("query", Enumerable.Repeat("a", 33).ToArray()))));
        await Assert.ThrowsAsync<ArgumentException>(() => client.EmbedKnowledgeAsync(
            new CloudKnowledgeEmbedRequest(new CloudKnowledgeEmbedInput("query", [new string('a', 8193)]))));
        await Assert.ThrowsAsync<ArgumentException>(() => client.EmbedKnowledgeAsync(
            new CloudKnowledgeEmbedRequest(new CloudKnowledgeEmbedInput("passage", Enumerable.Repeat(new string('a', 8192), 9).ToArray()))));

        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Problem_responses_map_to_OpenConnectCloudException_with_code_traceId_and_retryable()
    {
        var handler = new StubHandler((_, _) =>
        {
            const string problem = """
            {
              "title": "Rate limit exceeded",
              "code": "rate_limited",
              "traceId": "abcdef0123456789abcdef0123456789",
              "retryable": true,
              "detail": "Try again shortly."
            }
            """;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
            {
                Content = new StringContent(problem, Encoding.UTF8, "application/problem+json")
            });
        });

        var client = CreateClient(handler);

        var analyticsEx = await Assert.ThrowsAsync<OpenConnectCloudException>(() => client.AnalyzeAsync(
            new CloudAnalyticsRequest(new CloudAnalyticsInput("f", "ms", "lin", [1.0]))));
        Assert.Equal("rate_limited", analyticsEx.Code);
        Assert.Equal("abcdef0123456789abcdef0123456789", analyticsEx.TraceId);
        Assert.True(analyticsEx.Retryable);

        var embedEx = await Assert.ThrowsAsync<OpenConnectCloudException>(() => client.EmbedKnowledgeAsync(
            new CloudKnowledgeEmbedRequest(new CloudKnowledgeEmbedInput("query", ["hello"]))));
        Assert.Equal("rate_limited", embedEx.Code);
        Assert.Equal("abcdef0123456789abcdef0123456789", embedEx.TraceId);
        Assert.True(embedEx.Retryable);
    }

    private static OpenConnectCloudClient CreateClient(HttpMessageHandler handler)
    {
        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("https://cloud.example.test/") };
        var options = Options.Create(new OpenConnectCloudOptions
        {
            Endpoint = new Uri("https://cloud.example.test/"),
            ApiKey = "test-api-key",
            RequirePrivacyEgressApproval = false
        });
        return new OpenConnectCloudClient(httpClient, options);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> sendAsync) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            sendAsync(request, cancellationToken);
    }
}
