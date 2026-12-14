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
            ApiKey = "test-cloud-key",
            RequirePrivacyEgressApproval = false,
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

        var client = CreateClient(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
            response.Headers.Add("x-openconnect-finish-reason", "length");
            return response;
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
        Assert.Equal("length", events[2].FinishReason);
    }

    [Fact]
    public async Task ChatAsync_ExposesFinishReasonWithoutChangingJsonContract()
    {
        var client = CreateClient(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"schemaVersion":"openconnect.cloud.inference.result/v1","requestId":"11111111-1111-1111-1111-111111111111","modelId":"model-1","traceId":"trace","output":"partial","usage":{"inputTokens":2,"outputTokens":4}}""", Encoding.UTF8, "application/json")
            };
            response.Headers.Add("x-openconnect-finish-reason", "length");
            return response;
        });
        var result = await client.ChatAsync(new CloudChatRequest("model-1", new CloudChatInput([new CloudChatMessage("user", "hi")]),
            "11111111-1111-1111-1111-111111111111"));
        Assert.Equal("length", result.FinishReason);
        Assert.DoesNotContain("finishReason", JsonSerializer.Serialize(result), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ChatAsync_RoundTripsOfferedToolAndScreenedCall()
    {
        var requestId = Guid.NewGuid().ToString("D");
        var tools = new[] { new CloudChatTool("function", new CloudChatFunction("lookup", JsonSerializer.SerializeToElement(new { type = "object" }), "Find a guide")) };
        var input = new CloudChatInput([new CloudChatMessage("user", "Find a guide")]) { Tools = tools, ToolChoice = "auto" };
        var client = CreateClient(request =>
        {
            using var sent = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            Assert.Equal("lookup", sent.RootElement.GetProperty("input").GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());
            Assert.Equal("auto", sent.RootElement.GetProperty("input").GetProperty("tool_choice").GetString());
            var json = JsonSerializer.Serialize(new
            {
                schemaVersion = "openconnect.cloud.inference.result/v1",
                requestId,
                modelId = "model-1",
                traceId = "trace",
                output = "",
                usage = new { inputTokens = 2, outputTokens = 1 },
                toolCalls = new[] { new { id = "call-1", type = "function", function = new { name = "lookup", arguments = "{\"id\":\"v1\"}" } } }
            });
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            response.Headers.Add("x-openconnect-finish-reason", "tool_calls");
            return response;
        });
        var result = await client.ChatAsync(new CloudChatRequest("model-1", input, requestId));
        Assert.Equal("tool_calls", result.FinishReason);
        Assert.Equal("lookup", Assert.Single(result.ToolCalls!).Function.Name);
    }

    [Fact]
    public async Task BufferedStream_EmitsToolCallOnlyOnTerminalEvent()
    {
        var requestId = Guid.NewGuid().ToString("D");
        var tools = new[] { new CloudChatTool("function", new CloudChatFunction("lookup", JsonSerializer.SerializeToElement(new { type = "object" }))) };
        var json = JsonSerializer.Serialize(new
        {
            schemaVersion = "openconnect.cloud.inference.result/v1",
            requestId,
            modelId = "model-1",
            traceId = "trace",
            output = "",
            usage = new { inputTokens = 2, outputTokens = 1 },
            toolCalls = new[] { new { id = "call-1", type = "function", function = new { name = "lookup", arguments = "{}" } } }
        });
        var client = CreateClient(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            response.Headers.Add("x-openconnect-finish-reason", "tool_calls");
            return response;
        });
        var request = new CloudChatRequest("model-1", new CloudChatInput([new CloudChatMessage("user", "hi")]) { Tools = tools }, requestId);
        var events = new List<CloudChatStreamEvent>();
        await foreach (var item in client.StreamChatAsync(request))
            events.Add(item);
        Assert.Equal(2, events.Count);
        Assert.Null(events[0].ToolCalls);
        Assert.Equal(CloudChatStreamEventKind.Completed, events[1].Kind);
        Assert.Equal("lookup", Assert.Single(events[1].ToolCalls!).Function.Name);
    }

    [Fact]
    public async Task ChatAsync_SerializesToolHistoryUsingProviderWireNames()
    {
        var priorCall = new CloudChatToolCall("call-1", "function", new CloudChatFunctionCall("lookup", "{}"));
        var tools = new[] { new CloudChatTool("function", new CloudChatFunction("lookup", JsonSerializer.SerializeToElement(new { type = "object" }))) };
        var client = CreateClient(request =>
        {
            using var sent = JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult());
            var messages = sent.RootElement.GetProperty("input").GetProperty("messages");
            Assert.Equal("call-1", messages[1].GetProperty("tool_calls")[0].GetProperty("id").GetString());
            Assert.Equal("call-1", messages[2].GetProperty("tool_call_id").GetString());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                """{"schemaVersion":"openconnect.cloud.inference.result/v1","requestId":"11111111-1111-1111-1111-111111111111","modelId":"model-1","traceId":"trace","output":"done","usage":{"inputTokens":2,"outputTokens":1}}""", Encoding.UTF8, "application/json")
            };
        });
        var input = new CloudChatInput([new CloudChatMessage("user", "find"),
            new CloudChatMessage("assistant", "") { ToolCalls = [priorCall] },
            new CloudChatMessage("tool", "found") { ToolCallId = "call-1" }])
        { Tools = tools };
        Assert.Equal("done", (await client.ChatAsync(new CloudChatRequest("model-1", input,
            "11111111-1111-1111-1111-111111111111"))).Output);
    }

    [Fact]
    public async Task StreamChatAsync_RejectsIncrementalToolCallsUntilSupported()
    {
        var tools = new[] { new CloudChatTool("function", new CloudChatFunction("lookup", JsonSerializer.SerializeToElement(new { type = "object" }))) };
        var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("", Encoding.UTF8, "text/event-stream") });
        var request = new CloudChatRequest("model-1", new CloudChatInput([new CloudChatMessage("user", "hi")]) { Tools = tools });
        await Assert.ThrowsAsync<InvalidDataException>(async () => { await foreach (var _ in client.StreamChatAsync(request)) { } });
    }

    [Theory]
    [InlineData("schema")]
    [InlineData("request")]
    [InlineData("model")]
    public async Task ChatAsync_RejectsUnboundResponseWithoutToolCalls(string mismatch)
    {
        var requestId = Guid.NewGuid().ToString("D");
        var json = JsonSerializer.Serialize(new
        {
            schemaVersion = mismatch == "schema" ? "other" : "openconnect.cloud.inference.result/v1",
            requestId = mismatch == "request" ? Guid.NewGuid().ToString("D") : requestId,
            modelId = mismatch == "model" ? "other" : "model-1",
            traceId = "trace",
            output = "answer",
            usage = new { inputTokens = 2, outputTokens = 1 }
        });
        var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => client.ChatAsync(new CloudChatRequest("model-1",
            new CloudChatInput([new CloudChatMessage("user", "hi")]), requestId)));
    }

    [Theory]
    [InlineData("missingUsage")]
    [InlineData("negativeInput")]
    [InlineData("negativeOutput")]
    [InlineData("excessOutput")]
    [InlineData("missingOutput")]
    public async Task ChatAsync_RejectsInvalidOutputOrUsage(string invalid)
    {
        var requestId = Guid.NewGuid().ToString("D");
        var json = JsonSerializer.Serialize(new
        {
            schemaVersion = "openconnect.cloud.inference.result/v1",
            requestId,
            modelId = "model-1",
            traceId = "trace",
            output = invalid == "missingOutput" ? null : "answer",
            usage = invalid == "missingUsage" ? null : new
            {
                inputTokens = invalid == "negativeInput" ? -1 : 2,
                outputTokens = invalid == "negativeOutput" ? -1 : invalid == "excessOutput" ? 11 : 1
            }
        });
        var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => client.ChatAsync(new CloudChatRequest("model-1",
            new CloudChatInput([new CloudChatMessage("user", "hi")], MaxTokens: 10), requestId)));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"inputTokens\":-1,\"outputTokens\":1}")]
    [InlineData("{\"inputTokens\":1,\"outputTokens\":11}")]
    [InlineData("{\"inputTokens\":\"1\",\"outputTokens\":1}")]
    [InlineData("42")]
    public async Task StreamChatAsync_RejectsMalformedUsage(string usageJson)
    {
        var requestId = Guid.NewGuid().ToString("D");
        var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                $$"""
                data: {"schemaVersion":"openconnect.cloud.inference.stream/v1","requestId":"{{requestId}}","claimId":"claim","modelId":"model-1","kind":"started","sequence":0}

                data: {"schemaVersion":"openconnect.cloud.inference.stream/v1","requestId":"{{requestId}}","claimId":"claim","modelId":"model-1","kind":"completed","sequence":1,"usage":{{usageJson}}}

                """, Encoding.UTF8, "text/event-stream")
        });
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in client.StreamChatAsync(new CloudChatRequest("model-1",
                new CloudChatInput([new CloudChatMessage("user", "hi")], MaxTokens: 10), requestId)))
            { }
        });
    }

    [Theory]
    [InlineData("other", "{}", "tool_calls")]
    [InlineData("lookup", "{\"x\":1,\"x\":2}", "tool_calls")]
    [InlineData("lookup", "{}", "stop")]
    public async Task ChatAsync_RejectsInvalidOrUnofferedToolCall(string name, string arguments, string finishReason)
    {
        var requestId = Guid.NewGuid().ToString("D");
        var tools = new[] { new CloudChatTool("function", new CloudChatFunction("lookup", JsonSerializer.SerializeToElement(new { type = "object" }))) };
        var json = JsonSerializer.Serialize(new
        {
            schemaVersion = "openconnect.cloud.inference.result/v1",
            requestId,
            modelId = "model-1",
            traceId = "trace",
            output = "",
            usage = new { inputTokens = 2, outputTokens = 1 },
            toolCalls = new[] { new { id = "call-1", type = "function", function = new { name, arguments } } }
        });
        var client = CreateClient(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            response.Headers.Add("x-openconnect-finish-reason", finishReason);
            return response;
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => client.ChatAsync(new CloudChatRequest("model-1",
            new CloudChatInput([new CloudChatMessage("user", "hi")]) { Tools = tools }, requestId)));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("stop,length")]
    public async Task StreamChatAsync_RejectsInvalidFinishReasonBeforeEmittingOutput(string reason)
    {
        var requestId = Guid.NewGuid().ToString("D");
        var json = JsonSerializer.Serialize(new
        {
            schemaVersion = "openconnect.cloud.inference.result/v1",
            requestId,
            modelId = "model-1",
            traceId = "trace",
            output = "partial",
            usage = new { inputTokens = 2, outputTokens = 4 }
        });
        var client = CreateClient(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
            response.Headers.TryAddWithoutValidation("x-openconnect-finish-reason", reason);
            return response;
        });
        var request = new CloudChatRequest("model-1", new CloudChatInput([new CloudChatMessage("user", "hi")]), RequestId: requestId);
        var seen = new List<CloudChatStreamEvent>();
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var item in client.StreamChatAsync(request))
                seen.Add(item);
        });
        Assert.Empty(seen);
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

    [Theory]
    [InlineData("missingClaim")]
    [InlineData("wrongModel")]
    [InlineData("wrongVersion")]
    [InlineData("sequenceGap")]
    [InlineData("missingSequence")]
    [InlineData("deltaFirst")]
    public async Task StreamChatAsync_RejectsUnboundOrOutOfOrderEvents(string invalidCase)
    {
        var requestId = Guid.NewGuid().ToString("D");
        var payload = new Dictionary<string, object?>
        {
            ["schemaVersion"] = invalidCase == "wrongVersion" ? "other/v1" : "openconnect.cloud.inference.stream/v1",
            ["requestId"] = requestId,
            ["claimId"] = invalidCase == "missingClaim" ? null : "claim-1",
            ["modelId"] = invalidCase == "wrongModel" ? "other-model" : "model-1",
            ["kind"] = invalidCase == "deltaFirst" ? "delta" : "started",
            ["sequence"] = invalidCase == "sequenceGap" ? 1 : 0,
        };
        if (invalidCase == "missingSequence")
            payload.Remove("sequence");
        var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"data: {JsonSerializer.Serialize(payload)}\n\n", Encoding.UTF8, "text/event-stream")
        });
        var request = new CloudChatRequest("model-1", new CloudChatInput([new CloudChatMessage("user", "hi")], 64, true), RequestId: requestId);
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in client.StreamChatAsync(request))
            { }
        });
    }

    [Fact]
    public async Task StreamChatAsync_RejectsBufferedResponseForAnotherRequest()
    {
        var requestId = Guid.NewGuid().ToString("D");
        var json = JsonSerializer.Serialize(new
        {
            schemaVersion = "openconnect.cloud.inference.result/v1",
            requestId = Guid.NewGuid().ToString("D"),
            modelId = "model-1",
            traceId = "trace",
            output = "wrong answer",
            usage = new { inputTokens = 1, outputTokens = 1 }
        });
        var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
        var request = new CloudChatRequest("model-1", new CloudChatInput([new CloudChatMessage("user", "hi")], 64, true), RequestId: requestId);
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in client.StreamChatAsync(request))
            { }
        });
    }

    [Fact]
    public async Task StreamChatAsync_RejectsAnOversizedUnterminatedLine()
    {
        var requestId = Guid.NewGuid().ToString("D");
        var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("data: " + new string('x', 2_100_000), Encoding.UTF8, "text/event-stream")
        });
        var request = new CloudChatRequest("model-1", new CloudChatInput([new CloudChatMessage("user", "hi")], 64, true), RequestId: requestId);
        var error = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in client.StreamChatAsync(request))
            { }
        });
        Assert.Contains("line exceeded", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamChatAsync_DeliversFirstEventBeforeNextChunkArrives()
    {
        var requestId = Guid.NewGuid().ToString("D");
        var started = JsonSerializer.Serialize(new
        {
            schemaVersion = "openconnect.cloud.inference.stream/v1",
            requestId,
            claimId = "claim-1",
            modelId = "model-1",
            kind = "started",
            sequence = 0
        });
        using var body = new GatedStream(Encoding.UTF8.GetBytes($"data: {started}\n\n"));
        var client = CreateClient(_ =>
        {
            var content = new StreamContent(body);
            content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        var request = new CloudChatRequest("model-1", new CloudChatInput([new CloudChatMessage("user", "hi")], 64, true), RequestId: requestId);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var events = client.StreamChatAsync(request, timeout.Token).GetAsyncEnumerator();
        try
        {
            Assert.True(await events.MoveNextAsync().AsTask().WaitAsync(timeout.Token));
            Assert.Equal(CloudChatStreamEventKind.Started, events.Current.Kind);
        }
        finally { body.Release(); }
    }

    private sealed class GatedStream(byte[] firstChunk) : Stream
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _sent;
        public void Release() => _release.TrySetResult();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sent)
            {
                _sent = true;
                firstChunk.CopyTo(buffer);
                return firstChunk.Length;
            }
            await _release.Task.WaitAsync(cancellationToken);
            return 0;
        }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
