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
            var json = JsonSerializer.Serialize(new { schemaVersion = "openconnect.cloud.inference.result/v1", requestId, modelId,
                traceId = "trace", output, usage = new { inputTokens = 2, outputTokens = 1 }, toolCalls = first ? call : null },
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
        var options = Options.Create(new OpenConnectCloudOptions { Endpoint = http.BaseAddress, ApiKey = "fixture-key" });
        var client = new CloudGatewayChatClient(new OpenConnectCloudClient(http, options), "model-1",
            DateTimeOffset.UtcNow.AddMilliseconds(300), TimeProvider.System);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")]).WaitAsync(TimeSpan.FromSeconds(3)));
    }

    private static CloudGatewayChatClient CreateClient(Func<HttpRequestMessage, HttpResponseMessage> handler)
    {
        var http = new HttpClient(new Handler(handler)) { BaseAddress = new Uri("https://cloud.example.test/") };
        var options = Options.Create(new OpenConnectCloudOptions { Endpoint = http.BaseAddress, ApiKey = "fixture-key" });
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
