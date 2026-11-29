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
        var result = await client.ChatAsync(new CloudChatRequest("model-1", new CloudChatInput([new CloudChatMessage("user", "hi")])));
        Assert.Equal("length", result.FinishReason);
        Assert.DoesNotContain("finishReason", JsonSerializer.Serialize(result), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("stop,length")]
    public async Task StreamChatAsync_RejectsInvalidFinishReasonBeforeEmittingOutput(string reason)
    {
        var requestId = Guid.NewGuid().ToString("D");
        var json = JsonSerializer.Serialize(new { schemaVersion = "openconnect.cloud.inference.result/v1", requestId,
            modelId = "model-1", traceId = "trace", output = "partial", usage = new { inputTokens = 2, outputTokens = 4 } });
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
            await foreach (var item in client.StreamChatAsync(request)) seen.Add(item);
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
        if (invalidCase == "missingSequence") payload.Remove("sequence");
        var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"data: {JsonSerializer.Serialize(payload)}\n\n", Encoding.UTF8, "text/event-stream")
        });
        var request = new CloudChatRequest("model-1", new CloudChatInput([new CloudChatMessage("user", "hi")], 64, true), RequestId: requestId);
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in client.StreamChatAsync(request)) { }
        });
    }

    [Fact]
    public async Task StreamChatAsync_RejectsBufferedResponseForAnotherRequest()
    {
        var requestId = Guid.NewGuid().ToString("D");
        var json = JsonSerializer.Serialize(new { schemaVersion = "openconnect.cloud.inference.result/v1",
            requestId = Guid.NewGuid().ToString("D"), modelId = "model-1", traceId = "trace", output = "wrong answer",
            usage = new { inputTokens = 1, outputTokens = 1 } });
        var client = CreateClient(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
        var request = new CloudChatRequest("model-1", new CloudChatInput([new CloudChatMessage("user", "hi")], 64, true), RequestId: requestId);
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in client.StreamChatAsync(request)) { }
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
            await foreach (var _ in client.StreamChatAsync(request)) { }
        });
        Assert.Contains("line exceeded", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamChatAsync_DeliversFirstEventBeforeNextChunkArrives()
    {
        var requestId = Guid.NewGuid().ToString("D");
        var started = JsonSerializer.Serialize(new { schemaVersion = "openconnect.cloud.inference.stream/v1",
            requestId, claimId = "claim-1", modelId = "model-1", kind = "started", sequence = 0 });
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
