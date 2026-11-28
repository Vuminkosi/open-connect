using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using OpenConnect.Client.Cloud;
using Xunit;

namespace OpenConnect.Client.Tests;

public sealed class OpenConnectCloudStreamingTests
{
    private static OpenConnectCloudClient CreateClient(Func<HttpRequestMessage, HttpResponseMessage> handler)
    {
        var httpClient = new HttpClient(new StubHandler(handler))
        {
            BaseAddress = new Uri("https://cloud.example.test/")
        };
        var options = Options.Create(new OpenConnectCloudOptions
        {
            Endpoint = new Uri("https://cloud.example.test/"),
            Authentication = CloudAuthenticationMode.ApiKey,
            ApiKey = "test-cloud-key"
        });
        return new OpenConnectCloudClient(httpClient, options);
    }

    [Fact]
    public async Task StreamChatAsync_ConsumesSseDeltasAndEnforcesSingleTerminalEvent()
    {
        var requestId = Guid.NewGuid().ToString("D");
        var ssePayload = string.Join("\n",
            $"data: {JsonSerializer.Serialize(new { schemaVersion = "openconnect.cloud.inference.stream/v1", requestId, claimId = "claim-1", modelId = "model-1", kind = "started", sequence = 0, mode = "streaming" })}",
            "",
            $"data: {JsonSerializer.Serialize(new { schemaVersion = "openconnect.cloud.inference.stream/v1", requestId, claimId = "claim-1", modelId = "model-1", kind = "delta", sequence = 1, delta = "Hello ", mode = "streaming" })}",
            "",
            $"data: {JsonSerializer.Serialize(new { schemaVersion = "openconnect.cloud.inference.stream/v1", requestId, claimId = "claim-1", modelId = "model-1", kind = "delta", sequence = 2, delta = "world", mode = "streaming" })}",
            "",
            $"data: {JsonSerializer.Serialize(new { schemaVersion = "openconnect.cloud.inference.stream/v1", requestId, claimId = "claim-1", modelId = "model-1", kind = "completed", sequence = 3, mode = "streaming", usage = new { inputTokens = 12, outputTokens = 5 } })}",
            "");

        var client = CreateClient(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ssePayload, Encoding.UTF8, "text/event-stream")
            };
            resp.Headers.Add("x-trace-id", "trace-sse-1");
            return resp;
        });

        var request = new CloudChatRequest(
            "model-1",
            new CloudChatInput([new CloudChatMessage("user", "hi")], MaxTokens: 64, Stream: true),
            RequestId: requestId);

        var events = new List<CloudChatStreamEvent>();
        await foreach (var ev in client.StreamChatAsync(request))
        {
            events.Add(ev);
        }

        Assert.Equal(4, events.Count);
        Assert.Equal(CloudChatStreamEventKind.Started, events[0].Kind);
        Assert.Equal("streaming", events[0].Mode);
        Assert.Equal("Hello ", events[1].Delta);
        Assert.Equal("world", events[2].Delta);
        Assert.Equal(CloudChatStreamEventKind.Completed, events[3].Kind);
        Assert.Equal(new CloudTokenUsage(12, 5), events[3].Usage);
        Assert.All(events, e => Assert.Equal("claim-1", e.ClaimId));
    }

    [Fact]
    public async Task StreamChatAsync_AdaptsBufferedJsonResponseHonestly()
    {
        var requestId = Guid.NewGuid().ToString("D");
        var json = JsonSerializer.Serialize(new
        {
            schemaVersion = "openconnect.cloud.inference.result/v1",
            requestId,
            modelId = "model-1",
            traceId = "trace-buf-1",
            output = "Buffered screened answer.",
            usage = new { inputTokens = 8, outputTokens = 4 }
        });

        var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });

        var request = new CloudChatRequest(
            "model-1",
            new CloudChatInput([new CloudChatMessage("user", "hi")], MaxTokens: 64, Stream: true),
            RequestId: requestId);

        var events = new List<CloudChatStreamEvent>();
        await foreach (var ev in client.StreamChatAsync(request))
        {
            events.Add(ev);
        }

        Assert.Equal(3, events.Count);
        Assert.All(events, e => Assert.Equal("buffered", e.Mode));
        Assert.Equal(CloudChatStreamEventKind.Started, events[0].Kind);
        Assert.Equal(CloudChatStreamEventKind.Delta, events[1].Kind);
        Assert.Equal("Buffered screened answer.", events[1].Delta);
        Assert.Equal(CloudChatStreamEventKind.Completed, events[2].Kind);
        Assert.Equal(new CloudTokenUsage(8, 4), events[2].Usage);
    }

    [Fact]
    public async Task StreamChatAsync_EmitsTerminalErrorOnTruncatedStreamWithoutTerminalEvent()
    {
        var requestId = Guid.NewGuid().ToString("D");
        var truncatedSse =
            $"data: {JsonSerializer.Serialize(new { schemaVersion = "openconnect.cloud.inference.stream/v1", requestId, claimId = "claim-t", modelId = "model-1", kind = "started", sequence = 0 })}\n\n";

        var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(truncatedSse, Encoding.UTF8, "text/event-stream")
        });

        var request = new CloudChatRequest(
            "model-1",
            new CloudChatInput([new CloudChatMessage("user", "hi")], MaxTokens: 64, Stream: true),
            RequestId: requestId);

        var events = new List<CloudChatStreamEvent>();
        await foreach (var ev in client.StreamChatAsync(request))
        {
            events.Add(ev);
        }

        Assert.Equal(2, events.Count);
        Assert.Equal(CloudChatStreamEventKind.Started, events[0].Kind);
        Assert.Equal(CloudChatStreamEventKind.Error, events[1].Kind);
        Assert.Equal("stream_truncated", events[1].ErrorCode);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
