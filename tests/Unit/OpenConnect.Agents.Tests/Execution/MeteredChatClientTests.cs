using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using OpenConnect.Abstractions;
using OpenConnect.Agents.Execution;
using OpenConnect.Metering;
using Xunit;

namespace OpenConnect.Agents.Tests.Execution;

public sealed class MeteredChatClientTests
{
    [Fact]
    public async Task Exceeding_budget_throws_typed_denial_and_never_invokes_inner_client()
    {
        var tenant = new TenantId(Ulid.NewUlid());
        var scope = BudgetScope.ForTenant(tenant, "chat");
        var guard = new InMemoryBudgetGuard(new Dictionary<string, decimal> { [scope] = 0.01m });
        var catalog = new InMemoryPriceCatalog();
        var meter = new DefaultModelUsageMeter(catalog);
        var ledger = new InMemoryUsageLedger();
        var inner = new FakeChatClient();

        var client = new MeteredChatClient(
            inner,
            guard,
            meter,
            ledger,
            new MeteredChatClientOptions("openai", "gpt-4o-mini", tenant, EstimatedCostPerCall: 0.05m, Scope: "chat"));

        var ex = await Assert.ThrowsAsync<BudgetExceededException>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "hello")]));
        Assert.Equal(BudgetExceededException.DefaultErrorCode, ex.ErrorCode);
        Assert.Equal(0, inner.CallCount);

        await Assert.ThrowsAsync<BudgetExceededException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hello")]))
            {
            }
        });
        Assert.Equal(0, inner.CallCount);
    }

    [Fact]
    public async Task Non_streaming_and_streaming_append_one_event_each_and_retry_with_same_event_id_does_not_double_charge()
    {
        var tenant = new TenantId(Ulid.NewUlid());
        var scope = BudgetScope.ForTenant(tenant, "chat");
        var guard = new InMemoryBudgetGuard(new Dictionary<string, decimal> { [scope] = 10.00m });
        var catalog = new InMemoryPriceCatalog();
        catalog.SetPrice("openai", "gpt-4o-mini", new ModelPrice(InputPerMillion: 1_000m, OutputPerMillion: 2_000m));
        var meter = new DefaultModelUsageMeter(catalog);
        var ledger = new InMemoryUsageLedger();
        var inner = new FakeChatClient(inputTokens: 1000, outputTokens: 500);

        var fixedRetryId = Ulid.NewUlid();
        var client = new MeteredChatClient(
            inner,
            guard,
            meter,
            ledger,
            new MeteredChatClientOptions("openai", "gpt-4o-mini", tenant, EstimatedCostPerCall: 5.00m, Scope: "chat")
            {
                EventIdFactory = () => fixedRetryId
            });

        // First call charges exact cost: (1000*1000 + 500*2000) / 1_000_000 = 2.00m
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "first")]);
        Assert.Equal(2.00m, guard.Spent(scope));
        Assert.Single(ledger.GetByTenant(tenant));

        // Retry with the SAME EventId is idempotent and must NOT double-charge.
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "first")]);
        Assert.Equal(2.00m, guard.Spent(scope));
        Assert.Single(ledger.GetByTenant(tenant));

        // Streaming call with a fresh EventId appends exactly one more event.
        var streamingClient = new MeteredChatClient(
            inner,
            guard,
            meter,
            ledger,
            new MeteredChatClientOptions("openai", "gpt-4o-mini", tenant, EstimatedCostPerCall: 5.00m, Scope: "chat"));

        var chunks = 0;
        await foreach (var _ in streamingClient.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "stream")]))
            chunks++;

        Assert.True(chunks >= 2);
        Assert.Equal(4.00m, guard.Spent(scope));
        Assert.Equal(2, ledger.GetByTenant(tenant).Count);
    }

    [Fact]
    public async Task Unknown_model_price_records_unknown_cost_and_honors_deny_policy()
    {
        var tenant = new TenantId(Ulid.NewUlid());
        var scope = BudgetScope.ForTenant(tenant);
        var guard = new InMemoryBudgetGuard(new Dictionary<string, decimal> { [scope] = 10.00m }, MissingCostPolicy.Deny);
        var meter = new DefaultModelUsageMeter(new InMemoryPriceCatalog());
        var ledger = new InMemoryUsageLedger();
        var inner = new FakeChatClient(inputTokens: 100, outputTokens: 50);

        var client = new MeteredChatClient(
            inner,
            guard,
            meter,
            ledger,
            new MeteredChatClientOptions("openai", "unpriced-model", tenant, EstimatedCostPerCall: 1.00m));

        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi")]);

        var events = ledger.GetByTenant(tenant);
        Assert.Single(events);
        Assert.Equal(CostState.Unknown, events[0].CostState);
        Assert.Null(events[0].Cost);

        // Next call is denied because MissingCostPolicy.Deny blocked the scope.
        await Assert.ThrowsAsync<BudgetExceededException>(() =>
            client.GetResponseAsync([new ChatMessage(ChatRole.User, "hi again")]));
        Assert.Equal(1, inner.CallCount);
    }

    private sealed class FakeChatClient(long inputTokens = 100, long outputTokens = 50) : IChatClient
    {
        public int CallCount { get; private set; }

        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            var response = new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok"))
            {
                ModelId = options?.ModelId ?? "gpt-4o-mini",
                Usage = new UsageDetails
                {
                    InputTokenCount = inputTokens,
                    OutputTokenCount = outputTokens,
                    TotalTokenCount = inputTokens + outputTokens
                }
            };
            return Task.FromResult(response);
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            CallCount++;
            yield return new ChatResponseUpdate(ChatRole.Assistant, "hello ");
            var usageUpdate = new ChatResponseUpdate
            {
                ModelId = options?.ModelId ?? "gpt-4o-mini",
                Contents =
                [
                    new UsageContent(new UsageDetails
                    {
                        InputTokenCount = inputTokens,
                        OutputTokenCount = outputTokens,
                        TotalTokenCount = inputTokens + outputTokens
                    })
                ]
            };
            yield return usageUpdate;
            await Task.CompletedTask;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
