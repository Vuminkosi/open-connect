using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using OpenConnect.Client.Cloud;
using OpenConnect.Docs.AssistantHost.Execution;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class CloudGatewayChatClientTests
{
    [Fact]
    public async Task StreamingRequestsUseGatewayStreamAndPreserveDeltasAndUsage()
    {
        var requestedStream = false;
        var client = CreateClient(request =>
        {
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            requestedStream = body.RootElement.GetProperty("input").GetProperty("stream").GetBoolean();
            var requestId = body.RootElement.GetProperty("requestId").GetString();
            string Frame(string kind, int sequence, string? delta = null) => "data: " + JsonSerializer.Serialize(new
            {
                schemaVersion = "openconnect.cloud.inference.stream/v1",
                requestId,
                claimId = "claim",
                modelId = "model-1",
                kind,
                sequence,
                delta,
                usage = kind == "completed" ? new { inputTokens = 2, outputTokens = 3 } : null
            }) + "\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                Frame("started", 0) + Frame("delta", 1, "hello") + Frame("delta", 2, " world") + Frame("completed", 3), Encoding.UTF8, "text/event-stream")
            };
        });
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
            updates.Add(update);
        Assert.True(requestedStream);
        Assert.Equal("hello world", string.Concat(updates.SelectMany(update => update.Contents).OfType<TextContent>().Select(item => item.Text)));
        var usage = Assert.Single(updates.SelectMany(update => update.Contents).OfType<UsageContent>());
        Assert.Equal(2, usage.Details.InputTokenCount);
        Assert.Equal(3, usage.Details.OutputTokenCount);
    }

    [Fact]
    public async Task StreamingPreservesToolCallsFromScreenedBufferedResponse()
    {
        var client = CreateClient(request =>
        {
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var result = new
            {
                schemaVersion = "openconnect.cloud.inference.result/v1",
                requestId = body.RootElement.GetProperty("requestId").GetString(),
                modelId = "model-1",
                traceId = "trace",
                output = "",
                usage = new { inputTokens = 2, outputTokens = 1 },
                toolCalls = new[] { new { id = "call-1", type = "function", function = new { name = "lookup", arguments = "{\"id\":\"v1\"}" } } }
            };
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(result), Encoding.UTF8, "application/json") };
            response.Headers.Add("x-openconnect-finish-reason", "tool_calls");
            return response;
        });
        var options = new ChatOptions { Tools = [AIFunctionFactory.Create((string id) => id, "lookup")] };
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")], options))
            updates.Add(update);
        var call = Assert.Single(updates.SelectMany(update => update.Contents).OfType<FunctionCallContent>());
        Assert.Equal("lookup", call.Name);
        Assert.Equal("call-1", call.CallId);
        Assert.Equal(ChatFinishReason.ToolCalls, updates[^1].FinishReason);
    }

    [Fact]
    public async Task StreamingMafAgentExecutesToolFromScreenedGatewayResponse()
    {
        var requests = 0;
        var client = CreateClient(request =>
        {
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            Assert.True(body.RootElement.GetProperty("input").GetProperty("stream").GetBoolean());
            var first = ++requests == 1;
            var calls = new[] { new { id = "call-1", type = "function", function = new { name = "lookup", arguments = "{\"id\":\"v1\"}" } } };
            var result = new
            {
                schemaVersion = "openconnect.cloud.inference.result/v1",
                requestId = body.RootElement.GetProperty("requestId").GetString(),
                modelId = "model-1",
                traceId = "trace",
                output = first ? "" : "Guide found.",
                usage = new { inputTokens = 2, outputTokens = 1 },
                toolCalls = first ? calls : null
            };
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(result,
                new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }), Encoding.UTF8, "application/json")
            };
            response.Headers.Add("x-openconnect-finish-reason", first ? "tool_calls" : "stop");
            return response;
        });
        var invoked = 0;
        var function = AIFunctionFactory.Create((string id) => { invoked++; return $"guide:{id}"; }, "lookup");
        var agent = client.AsAIAgent(name: "test", tools: [function]);
        var text = new StringBuilder();
        await foreach (var update in agent.RunStreamingAsync("Find the guide"))
            text.Append(update.Text);
        Assert.Equal("Guide found.", text.ToString());
        Assert.Equal(1, invoked);
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task StreamingRejectsAnEmptyBufferedResult()
    {
        var client = CreateClient(request =>
        {
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var result = new
            {
                schemaVersion = "openconnect.cloud.inference.result/v1",
                requestId = body.RootElement.GetProperty("requestId").GetString(),
                modelId = "model-1",
                traceId = "trace",
                output = "",
                usage = new { inputTokens = 2, outputTokens = 0 }
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(result), Encoding.UTF8, "application/json") };
        });
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")]))
            { }
        });
    }

    [Fact]
    public async Task StreamingDoesNotReleaseBufferedEventsAfterCallerCancellation()
    {
        var client = CreateClient(request =>
        {
            using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var requestId = body.RootElement.GetProperty("requestId").GetString();
            string Frame(string kind, int sequence, string? delta = null) => "data: " + JsonSerializer.Serialize(new
            { schemaVersion = "openconnect.cloud.inference.stream/v1", requestId, claimId = "claim", modelId = "model-1", kind, sequence, delta }) + "\n\n";
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                Frame("started", 0) + Frame("delta", 1, "must not escape") + Frame("completed", 2), Encoding.UTF8, "text/event-stream")
            };
        });
        using var cancellation = new CancellationTokenSource();
        await using var stream = client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")], cancellationToken: cancellation.Token).GetAsyncEnumerator();
        Assert.True(await stream.MoveNextAsync());
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await stream.MoveNextAsync());
    }

    [Fact]
    public async Task StreamingCancellationReachesTheGateway()
    {
        using var http = new HttpClient(new WaitingHandler()) { BaseAddress = new Uri("https://cloud.example.test/") };
        var options = Options.Create(new OpenConnectCloudOptions { Endpoint = http.BaseAddress, ApiKey = "fixture-key", RequirePrivacyEgressApproval = false });
        var client = new CloudGatewayChatClient(new OpenConnectCloudClient(http, options), "model-1", DateTimeOffset.UtcNow.AddMinutes(1), TimeProvider.System);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")], cancellationToken: cancellation.Token))
            { }
        });
    }

    [Fact]
    public async Task MafExecutesOfferedFunctionAndReturnsGatewayResult()
    {
        var requests = new List<JsonDocument>();
        var client = CreateClient(request =>
        {
            var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            requests.Add(body);
            var root = body.RootElement;
            var requestId = root.GetProperty("requestId").GetString();
            var modelId = root.GetProperty("modelId").GetString();
            var first = requests.Count == 1;
            var output = first ? "" : "Guide found.";
            var call = new[] { new { id = "call-1", type = "function", function = new { name = "lookup", arguments = "{\"id\":\"v1\"}" } } };
            var json = JsonSerializer.Serialize(new
            {
                schemaVersion = "openconnect.cloud.inference.result/v1",
                requestId,
                modelId,
                traceId = "trace",
                output,
                usage = new { inputTokens = 2, outputTokens = 1 },
                toolCalls = first ? call : null
            },
                new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            response.Headers.Add("x-openconnect-finish-reason", first ? "tool_calls" : "stop");
            return response;
        });
        try
        {
            var invoked = 0;
            var function = AIFunctionFactory.Create((string id) => { invoked++; return $"guide:{id}"; }, "lookup");
            var agent = client.AsAIAgent(name: "test", tools: [function]);
            var result = await agent.RunAsync("Find the guide");
            Assert.Equal("Guide found.", result.Text);
            Assert.Equal(1, invoked);
            Assert.Equal(2, requests.Count);
            var firstInput = requests[0].RootElement.GetProperty("input");
            Assert.Equal("lookup", firstInput.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());
            var secondMessages = requests[1].RootElement.GetProperty("input").GetProperty("messages");
            var toolResult = secondMessages.EnumerateArray().Single(m => m.GetProperty("role").GetString() == "tool");
            Assert.Equal("call-1", toolResult.GetProperty("tool_call_id").GetString());
            Assert.Equal("guide:v1", toolResult.GetProperty("content").GetString());
        }
        finally { foreach (var request in requests) request.Dispose(); }
    }

    [Fact]
    public async Task AdapterRejectsUnsupportedContentBeforeCallingGateway()
    {
        var calls = 0;
        var client = CreateClient(_ => { calls++; throw new InvalidOperationException(); });
        var options = new ChatOptions { Temperature = 0.5f };
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")], options));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task ExecutionDeadlineCancelsAnInFlightGatewayRequest()
    {
        using var http = new HttpClient(new WaitingHandler()) { BaseAddress = new Uri("https://cloud.example.test/") };
        var options = Options.Create(new OpenConnectCloudOptions { Endpoint = http.BaseAddress, ApiKey = "fixture-key", RequirePrivacyEgressApproval = false });
        var client = new CloudGatewayChatClient(new OpenConnectCloudClient(http, options), "model-1",
            DateTimeOffset.UtcNow.AddMilliseconds(300), TimeProvider.System);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")]).WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task ScopedChatEgressApproval_EnforcesCapabilityOriginAndDeadline()
    {
        var origin = new Uri("https://cloud.example.test/");
        var now = DateTimeOffset.UtcNow;
        var approval = new CloudTaskChatProvider.ScopedChatEgressApproval(origin, now.AddMinutes(1), TimeProvider.System);
        Assert.True(await approval.ApproveAsync(new CloudEgressRequest("inference.chat", new Uri("https://cloud.example.test/v1")), CancellationToken.None));
        Assert.False(await approval.ApproveAsync(new CloudEgressRequest("classification.classify", origin), CancellationToken.None));
        Assert.False(await approval.ApproveAsync(new CloudEgressRequest("inference.chat", new Uri("https://evil.example.test/")), CancellationToken.None));

        var expired = new CloudTaskChatProvider.ScopedChatEgressApproval(origin, now.AddMinutes(-1), TimeProvider.System);
        Assert.False(await expired.ApproveAsync(new CloudEgressRequest("inference.chat", origin), CancellationToken.None));
    }

    private static CloudGatewayChatClient CreateClient(Func<HttpRequestMessage, HttpResponseMessage> handler)
    {
        var http = new HttpClient(new Handler(handler)) { BaseAddress = new Uri("https://cloud.example.test/") };
        var options = Options.Create(new OpenConnectCloudOptions { Endpoint = http.BaseAddress, ApiKey = "fixture-key", RequirePrivacyEgressApproval = false });
        return new CloudGatewayChatClient(new OpenConnectCloudClient(http, options), "model-1", DateTimeOffset.UtcNow.AddMinutes(1), TimeProvider.System);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(handle(request));
    }

    private sealed class WaitingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Unreachable.");
        }
    }
}
