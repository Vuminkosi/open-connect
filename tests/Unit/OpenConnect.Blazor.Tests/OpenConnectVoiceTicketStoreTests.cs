using OpenConnect.Abstractions;
using OpenConnect.Components.Blazor.Voice;
using Xunit;

namespace OpenConnect.Blazor.Tests;

public sealed class OpenConnectVoiceTicketStoreTests
{
    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    [Fact]
    public void Reissuing_for_same_session_invalidates_earlier_ticket()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        var store = new OpenConnectVoiceTicketStore(clock);
        var sessionId = Ulid.NewUlid().ToString();

        var first = store.Issue(sessionId, "token-a");
        var second = store.Issue(sessionId, "token-a");

        Assert.NotEqual(first, second);
        Assert.False(store.TryConsume(first, sessionId, out _));
        Assert.True(store.TryConsume(second, sessionId, out var consumedToken));
        Assert.Equal("token-a", consumedToken);
    }

    [Fact]
    public void Per_token_limit_is_enforced_and_isolated_from_other_tokens()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        var store = new OpenConnectVoiceTicketStore(clock);

        var firstSession = Ulid.NewUlid().ToString();
        store.Issue(firstSession, "token-a");
        for (var i = 1; i < OpenConnectVoiceTicketStore.MaxTicketsPerToken; i++)
            store.Issue(Ulid.NewUlid().ToString(), "token-a");

        // A new session for the same token hits the per-token cap.
        var overflowSession = Ulid.NewUlid().ToString();
        Assert.False(store.TryIssue(overflowSession, "token-a", out var rejected));
        Assert.Null(rejected);
        Assert.Throws<InvalidOperationException>(() => store.Issue(overflowSession, "token-a"));

        // Re-issuing for an already-tracked session of token-a replaces its slot cleanly.
        var replaced = store.Issue(firstSession, "token-a");
        Assert.NotEmpty(replaced);

        // Another credential is unaffected by token-a hitting its per-token cap.
        var otherSession = Ulid.NewUlid().ToString();
        Assert.True(store.TryIssue(otherSession, "token-b", out var otherTicket));
        Assert.NotNull(otherTicket);
        Assert.True(store.TryConsume(otherTicket!, otherSession, out var otherConsumed));
        Assert.Equal("token-b", otherConsumed);
    }

    [Fact]
    public void Global_capacity_exhaustion_recovers_after_ticket_expiry()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        var store = new OpenConnectVoiceTicketStore(clock);

        for (var i = 0; i < 1024; i++)
            store.Issue(Ulid.NewUlid().ToString(), $"token-{i / OpenConnectVoiceTicketStore.MaxTicketsPerToken}");

        var extraSession = Ulid.NewUlid().ToString();
        Assert.False(store.TryIssue(extraSession, "fresh-token", out _));
        Assert.Throws<InvalidOperationException>(() => store.Issue(extraSession, "fresh-token"));

        // Advance past the 30-second lifetime so expired tickets are drained on demand.
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.True(store.TryIssue(extraSession, "fresh-token", out var recovered));
        Assert.NotNull(recovered);
        Assert.True(store.TryConsume(recovered!, extraSession, out var token));
        Assert.Equal("fresh-token", token);
    }
}
