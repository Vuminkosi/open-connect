using System.Net;
using System.Text.Json;
using OpenConnect.Abstractions;
using OpenConnect.QdrantVactor;
using Xunit;

namespace OpenConnect.QdrantVactor.Tests;

public sealed class VectorStoreRestTests
{
    [Fact]
    public async Task SemanticMemoryUpsertsUseDistinctQdrantIdsAndDeleteUsesTheMatchingId()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var provider = new SemanticMemorySearchProvider(new FixedEmbeddings(), Create(handler), new AllowScope());
        await provider.UpsertAsync(new("shared", "tenant-a", "agent-a", "first"));
        await provider.UpsertAsync(new("shared", "tenant-b", "agent-a", "second"));
        await provider.UpsertAsync(new("shared", "tenant-a", "agent-b", "third"));
        await provider.DeleteAsync(new("tenant-a", "agent-a", "shared"));
        using var a = JsonDocument.Parse(handler.Requests[0].Body!);
        using var b = JsonDocument.Parse(handler.Requests[1].Body!);
        using var c = JsonDocument.Parse(handler.Requests[2].Body!);
        using var deletion = JsonDocument.Parse(handler.Requests[3].Body!);
        var id = a.RootElement.GetProperty("points")[0].GetProperty("id").GetGuid();
        Assert.NotEqual(id, b.RootElement.GetProperty("points")[0].GetProperty("id").GetGuid());
        Assert.NotEqual(id, c.RootElement.GetProperty("points")[0].GetProperty("id").GetGuid());
        Assert.Equal(id, deletion.RootElement.GetProperty("filter").GetProperty("must")[2].GetProperty("has_id")[0].GetGuid());
    }

    [Fact]
    public async Task SemanticMemoryRestSearchReturnsOriginalDocumentId()
    {
        RecordingHandler handler = null!;
        handler = new RecordingHandler(request =>
        {
            if (request.Method == HttpMethod.Put)
                return new HttpResponseMessage(HttpStatusCode.OK);
            using var upsert = JsonDocument.Parse(handler.Requests[0].Body!);
            var point = upsert.RootElement.GetProperty("points")[0];
            var body = JsonSerializer.Serialize(new
            {
                result = new[] { new {
                id = point.GetProperty("id").GetGuid(), vector = new float[] { 1, 0 }, score = 0.9,
                payload = point.GetProperty("payload").Clone()
            } }
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        });
        var provider = new SemanticMemorySearchProvider(new FixedEmbeddings(), Create(handler), new AllowScope());
        await provider.UpsertAsync(new("document:one", "tenant-a", "agent-a", "content"));

        var match = Assert.Single((await provider.SearchAsync(new("tenant-a", "agent-a", "query", 10))).Matches);
        Assert.Equal("document:one", match.Document.Id);
        Assert.Equal("content", match.Document.Content);
    }

    [Fact]
    public async Task IndexerCreatedMemoryCanBeDeletedViaRestSemanticMemoryAndCrossScopeDeleteDoesNotRemove()
    {
        var points = new Dictionary<Guid, (string Tenant, string Agent, float[] Vector, JsonElement Payload)>();
        var handler = new RecordingHandler(request =>
        {
            var uri = request.RequestUri!.AbsolutePath;
            var rawBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(rawBody);
            if (request.Method == HttpMethod.Put && uri.EndsWith("/points", StringComparison.Ordinal))
            {
                foreach (var point in doc.RootElement.GetProperty("points").EnumerateArray())
                {
                    var id = point.GetProperty("id").GetGuid();
                    var vector = point.GetProperty("vector").EnumerateArray().Select(v => v.GetSingle()).ToArray();
                    var payload = point.GetProperty("payload").Clone();
                    points[id] = (payload.GetProperty("tenant").GetString()!, payload.GetProperty("agent").GetString()!, vector, payload);
                }
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            if (uri.EndsWith("/points/search", StringComparison.Ordinal))
            {
                var must = doc.RootElement.GetProperty("filter").GetProperty("must");
                var tenant = must[0].GetProperty("match").GetProperty("value").GetString();
                var agent = must[1].GetProperty("match").GetProperty("value").GetString();
                var matches = points
                    .Where(kv => kv.Value.Tenant == tenant && kv.Value.Agent == agent)
                    .Select(kv => new { id = kv.Key, vector = kv.Value.Vector, score = 0.95, payload = kv.Value.Payload })
                    .ToArray();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(new { result = matches }))
                };
            }

            if (uri.EndsWith("/points/delete", StringComparison.Ordinal))
            {
                var must = doc.RootElement.GetProperty("filter").GetProperty("must");
                var tenant = must[0].GetProperty("match").GetProperty("value").GetString();
                var agent = must[1].GetProperty("match").GetProperty("value").GetString();
                var ids = must[2].GetProperty("has_id").EnumerateArray().Select(e => e.GetGuid()).ToHashSet();
                foreach (var key in points.Where(kv => kv.Value.Tenant == tenant && kv.Value.Agent == agent && ids.Contains(kv.Key)).Select(kv => kv.Key).ToArray())
                    points.Remove(key);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var store = Create(handler);
        var committedEvent = new CommittedAgentEvent(
            Guid.Parse("22222222-2222-2222-2222-222222222222"), "tenant-a", "session-1", "exec-1", "agent-a",
            AgentExecutionMode.Interactive, "task.completed", 3, "proj-ref", DateTimeOffset.UtcNow);
        var indexer = new QdrantVactorIndexer(
            new SingleProjectionReader("projected sanitized content"),
            new FixedEmbeddings(),
            store,
            Microsoft.Extensions.Options.Options.Create(new QdrantVactorOptions
            {
                Enabled = true,
                Endpoint = new Uri("http://qdrant.test:6333"),
                VectorSize = 2
            }),
            new SingleEventSubscription(committedEvent));
        await indexer.RunAsync();

        var provider = new SemanticMemorySearchProvider(new FixedEmbeddings(), store, new AllowScope());
        var found = Assert.Single((await provider.SearchAsync(new("tenant-a", "agent-a", "query", 10))).Matches);
        Assert.Equal("projected sanitized content", found.Document.Content);

        // Cross-scope delete does not remove the point.
        await provider.DeleteAsync(new("tenant-b", "agent-a", found.Document.Id));
        await provider.DeleteAsync(new("tenant-a", "agent-b", found.Document.Id));
        Assert.Single((await provider.SearchAsync(new("tenant-a", "agent-a", "query", 10))).Matches);

        // Same-scope delete removes the indexer-created point.
        var result = await provider.DeleteWithResultAsync(new("tenant-a", "agent-a", found.Document.Id));
        Assert.Equal(MemoryDeletionOutcome.Acknowledged, result.Outcome);
        Assert.Empty((await provider.SearchAsync(new("tenant-a", "agent-a", "query", 10))).Matches);
    }

    private sealed class SingleProjectionReader(string content) : IProjectionReader
    {
        public Task<string?> ReadSanitizedAsync(string projectionReference, string tenantId, CancellationToken cancellationToken) =>
            Task.FromResult<string?>(content);
    }

    private sealed class SingleEventSubscription(CommittedAgentEvent committedEvent) : IAgentEventSubscriptionV2
    {
        public async IAsyncEnumerable<CommittedEventDelivery> SubscribeAsync(AgentEventSubscriptionOptions options, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return new CommittedEventDelivery(
                committedEvent,
                _ => ValueTask.CompletedTask,
                (_, _) => ValueTask.CompletedTask,
                false);
        }
    }

    private sealed class FixedEmbeddings : IEmbeddingGenerator
    {
        public ValueTask<ReadOnlyMemory<float>> GenerateAsync(string text, CancellationToken cancellationToken) =>
            ValueTask.FromResult<ReadOnlyMemory<float>>(new float[] { 1, 0 });
    }

    private sealed class AllowScope : IAgentScopeAuthorizer
    {
        public bool Authorize(string tenantId, string agentId) => true;
    }
    [Fact]
    public async Task UpsertUsesQdrantPutAndDeterministicUuidWithApiKeyHeader()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var store = Create(handler);
        var point = new VectorPoint(new string('a', 64), "tenant-a", "agent-a", "safe", new float[] { 0.25f, -0.5f }, 7);

        await store.UpsertAsync(point, default);
        await store.UpsertAsync(point, default);

        Assert.Equal(2, handler.Requests.Count);
        var first = handler.Requests[0];
        Assert.Equal(HttpMethod.Put, first.Method);
        Assert.Equal("http://qdrant.test:6333/collections/memory/points?wait=true", first.Uri);
        Assert.True(first.HasApiKey);
        using var one = JsonDocument.Parse(first.Body!);
        using var two = JsonDocument.Parse(handler.Requests[1].Body!);
        var id = one.RootElement.GetProperty("points")[0].GetProperty("id").GetGuid();
        Assert.Equal(id, two.RootElement.GetProperty("points")[0].GetProperty("id").GetGuid());
        Assert.Equal(2, one.RootElement.GetProperty("points")[0].GetProperty("vector").GetArrayLength());
        Assert.Equal("tenant-a", one.RootElement.GetProperty("points")[0].GetProperty("payload").GetProperty("tenant").GetString());
    }

    [Fact]
    public async Task UpsertRoundTripsPointMetadata()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var createdAt = DateTimeOffset.Parse("2025-01-02T03:04:05+00:00");
        var point = new VectorPoint("point-id", "tenant-a", "agent-a", "safe", new float[] { 1, 0 }, 7,
            "event-1", "session-1", "Sanitized", createdAt);

        await Create(handler).UpsertAsync(point, default);

        using var body = JsonDocument.Parse(Assert.Single(handler.Requests).Body!);
        var payload = body.RootElement.GetProperty("points")[0].GetProperty("payload");
        Assert.Equal("event-1", payload.GetProperty("event_id").GetString());
        Assert.Equal("session-1", payload.GetProperty("session_id").GetString());
        Assert.Equal("Sanitized", payload.GetProperty("privacy_class").GetString());
        Assert.Equal(createdAt, payload.GetProperty("created_at").GetDateTimeOffset());
    }

    [Fact]
    public async Task SearchPostsTenantAgentFilterAndRejectsCrossScopeResults()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"result":[{"id":"11111111-1111-4111-8111-111111111111","score":0.9,"vector":[1,0],"payload":{"tenant":"tenant-a","agent":"agent-a","content":"match","revision":4}},{"id":"22222222-2222-4222-8222-222222222222","score":0.8,"vector":[0,1],"payload":{"tenant":"tenant-b","agent":"agent-a","content":"wrong","revision":4}}]}""")
        });
        var results = await Create(handler).SearchAsync("tenant-a", "agent-a", new float[] { 1, 0 }, 5, default);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.EndsWith("/collections/memory/points/search", request.Uri);
        Assert.True(request.HasApiKey);
        using var body = JsonDocument.Parse(request.Body!);
        Assert.True(body.RootElement.GetProperty("with_vector").GetBoolean());
        var must = body.RootElement.GetProperty("filter").GetProperty("must");
        Assert.Equal("tenant", must[0].GetProperty("key").GetString());
        Assert.Equal("tenant-a", must[0].GetProperty("match").GetProperty("value").GetString());
        Assert.Equal("agent-a", must[1].GetProperty("match").GetProperty("value").GetString());
        Assert.Equal("match", Assert.Single(results).Content);
    }

    [Fact]
    public async Task SearchMapsQdrantScoreAndMetadata()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"result":[{"id":"11111111-1111-4111-8111-111111111111","score":0.75,"vector":[1,0],"payload":{"tenant":"tenant-a","agent":"agent-a","content":"match","revision":4,"event_id":"event-1","session_id":"session-1","privacy_class":"Sanitized","created_at":"2025-01-02T03:04:05+00:00"}}]}""")
        });

        var point = Assert.Single(await Create(handler).SearchAsync("tenant-a", "agent-a", new float[] { 1, 0 }, 5, default));

        Assert.Equal("event-1", point.EventId);
        Assert.Equal("session-1", point.SessionId);
        Assert.Equal("Sanitized", point.PrivacyClass);
        Assert.Equal(DateTimeOffset.Parse("2025-01-02T03:04:05+00:00"), point.CreatedAt);
        Assert.Equal(0.75, point.Score);
    }

    [Fact]
    public async Task SearchReportsDimensionMismatchWithoutLeakingPayload()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"result":[{"id":"11111111-1111-4111-8111-111111111111","vector":[1],"payload":{"tenant":"tenant-a","agent":"agent-a","content":"private content"}}]}""")
        });

        var error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            Create(handler).SearchAsync("tenant-a", "agent-a", new float[] { 1, 0 }, 5, default));

        Assert.Contains("dimension", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private content", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DeleteUsesTenantAgentAndPointIdFilter()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        await Create(handler).DeleteAsync("tenant-a", "agent-a", "11111111-1111-4111-8111-111111111111", default);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.EndsWith("/collections/memory/points/delete?wait=true", request.Uri);
        Assert.True(request.HasApiKey);
        using var body = JsonDocument.Parse(request.Body!);
        Assert.Equal(3, body.RootElement.GetProperty("filter").GetProperty("must").GetArrayLength());
    }

    private static QdrantVectorStoreRest Create(RecordingHandler handler) =>
        new(new HttpClient(handler), new Uri("http://qdrant.test:6333"), "not-asserted-secret", "memory", 2);

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!.ToString(), body, request.Headers.Contains("api-key")));
            return response(request);
        }
    }

    private sealed record RecordedRequest(HttpMethod Method, string Uri, string? Body, bool HasApiKey);
}
