using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Abstractions;
using OpenConnect.Hosting.AspNetCore;
using Xunit;

namespace OpenConnect.Hosting.Tests;

public sealed class InMemorySessionRetentionAndReplayGapTests
{
    private static readonly TenantId Tenant = new(Ulid.NewUlid());
    private static readonly PrincipalId Principal = new(Ulid.NewUlid());

    [Fact]
    public void Bound_connections_and_completed_interactions_stay_bounded_over_10000_iterations()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var journal = new InMemoryEventJournal(clock, TimeSpan.FromMinutes(1));
        var store = new InMemorySessionStore(journal, new InMemorySessionStoreOptions(), clock);
        var session = store.Create(Tenant, Principal);

        for (var i = 0; i < 10_000; i++)
        {
            using var reg = store.RegisterBoundConnection(session);
            Assert.NotNull(reg);
            var corr = Guid.NewGuid().ToString("D");
            Assert.True(journal.TryBindPendingInteraction(reg!.ConnectionId, corr));
            Assert.True(store.TryExpirePendingInteraction(session.Id, corr));
        }

        Assert.True(journal.UsedConnectionIdCount <= InMemoryEventJournal.MaxRetainedCompletedState,
            $"Expected bounded connection IDs, got {journal.UsedConnectionIdCount}");
        Assert.True(journal.PendingInteractionCount <= InMemoryEventJournal.MaxRetainedCompletedState,
            $"Expected bounded pending interactions, got {journal.PendingInteractionCount}");

        // After grace period elapses, the next registration prunes remaining completed state.
        clock.Advance(TimeSpan.FromMinutes(2));
        using (var finalReg = store.RegisterBoundConnection(session))
        {
            Assert.NotNull(finalReg);
            Assert.Equal(1, journal.UsedConnectionIdCount);
            Assert.Equal(0, journal.PendingInteractionCount);
        }
    }

    [Fact]
    public void Remove_session_drops_journal_events_pending_interactions_and_bound_connections()
    {
        var journal = new InMemoryEventJournal();
        var store = new InMemorySessionStore(journal);
        var session = store.Create(Tenant, Principal);
        store.AppendEvent(session.Id.Value, "task.accepted", "{}");
        using var reg = store.RegisterBoundConnection(session);
        Assert.NotNull(reg);
        Assert.True(journal.TryBindPendingInteraction(reg!.ConnectionId, Guid.NewGuid().ToString("D")));

        Assert.Single(store.GetEvents(session.Id.Value, 0));
        Assert.Equal(1, journal.SessionQueueCount);

        Assert.True(store.Remove(session.Id.Value));

        Assert.Empty(store.GetEvents(session.Id.Value, 0));
        Assert.Equal(0, journal.SessionQueueCount);
        Assert.Equal(0, store.GetConnectionCount(session.Id));
        Assert.Equal(0, journal.PendingInteractionCount);
    }

    [Fact]
    public void Session_limits_enforce_per_principal_cap_and_idle_ttl_eviction()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var journal = new InMemoryEventJournal(clock);
        var options = new InMemorySessionStoreOptions
        {
            MaxSessionsPerPrincipal = 2,
            MaxTotalSessions = 10,
            SessionIdleTtl = TimeSpan.FromMinutes(10)
        };
        var store = new InMemorySessionStore(journal, options, clock);

        var s1 = store.Create(Tenant, Principal);
        var s2 = store.Create(Tenant, Principal);
        store.AppendEvent(s1.Id.Value, "task.accepted", "{}");

        Assert.Throws<SessionLimitExceededException>(() => store.Create(Tenant, Principal));

        // HTTP endpoint surfaces 429 Too Many Requests.
        var ctx = CreateAuthenticatedContext(Tenant, Principal);
        var result = EndpointRouteBuilderExtensions.HandleCreateSession(ctx, null, store);
        Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status429TooManyRequests, ((IStatusCodeHttpResult)result).StatusCode);

        // Advance past idle TTL; expired sessions and their journal queues are evicted on next Create.
        clock.Advance(TimeSpan.FromMinutes(11));
        var s3 = store.Create(Tenant, Principal);
        Assert.NotNull(s3);
        Assert.Null(store.Get(s1.Id.Value));
        Assert.Null(store.Get(s2.Id.Value));
        Assert.Empty(store.GetEvents(s1.Id.Value, 0));
    }

    [Fact]
    public async Task Replay_window_signals_gap_below_window_and_no_gap_inside_or_above_window()
    {
        var journal = new InMemoryEventJournal();
        var store = new InMemorySessionStore(journal);
        var session = store.Create(Tenant, Principal);

        for (var i = 1; i <= 1200; i++)
            store.AppendEvent(session.Id.Value, "message.delta", $"{{\"index\":{i}}}");

        // Cursor below retained window (0 < 200): gap signaled, sequences 201..1200 returned.
        var belowCtx = CreateAuthenticatedContext(Tenant, Principal);
        var belowResult = await EndpointRouteBuilderExtensions.HandleGetSessionEventsAsync(session.Id.Value.ToString(), 0, belowCtx, store);
        Assert.Equal("1000", belowCtx.Response.Headers["X-OpenConnect-Retention-Limit"].ToString());
        Assert.Equal("201", belowCtx.Response.Headers["X-OpenConnect-Oldest-Sequence"].ToString());
        Assert.Equal("true", belowCtx.Response.Headers["X-OpenConnect-Replay-Gap"].ToString());
        var belowWindow = store.GetEventWindow(session.Id.Value, 0);
        Assert.True(belowWindow.HasReplayGap);
        Assert.Equal(201, belowWindow.OldestAvailableSequence);
        Assert.Equal(1000, belowWindow.Events.Count);
        Assert.Equal(201, belowWindow.Events[0].Sequence);

        // Cursor at exact boundary (200): next expected is 201 -> no gap.
        var boundaryCtx = CreateAuthenticatedContext(Tenant, Principal);
        await EndpointRouteBuilderExtensions.HandleGetSessionEventsAsync(session.Id.Value.ToString(), 200, boundaryCtx, store);
        Assert.False(boundaryCtx.Response.Headers.ContainsKey("X-OpenConnect-Replay-Gap"));

        // Cursor inside window (500): no gap, 700 events returned.
        var insideCtx = CreateAuthenticatedContext(Tenant, Principal);
        await EndpointRouteBuilderExtensions.HandleGetSessionEventsAsync(session.Id.Value.ToString(), 500, insideCtx, store);
        Assert.Equal("201", insideCtx.Response.Headers["X-OpenConnect-Oldest-Sequence"].ToString());
        Assert.False(insideCtx.Response.Headers.ContainsKey("X-OpenConnect-Replay-Gap"));
        Assert.Equal(700, store.GetEventWindow(session.Id.Value, 500).Events.Count);

        // Cursor above window (1200 / 1500): no gap, 0 events returned.
        var aboveCtx = CreateAuthenticatedContext(Tenant, Principal);
        await EndpointRouteBuilderExtensions.HandleGetSessionEventsAsync(session.Id.Value.ToString(), 1500, aboveCtx, store);
        Assert.False(aboveCtx.Response.Headers.ContainsKey("X-OpenConnect-Replay-Gap"));
        Assert.Empty(store.GetEventWindow(session.Id.Value, 1500).Events);
        Assert.NotNull(belowResult);
    }

    private static DefaultHttpContext CreateAuthenticatedContext(TenantId tenant, PrincipalId principal)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().BuildServiceProvider()
        };
        var identity = new ClaimsIdentity(
        [
            new Claim("tenant_id", tenant.Value.ToString()),
            new Claim("sub", principal.Value.ToString())
        ], "test");
        context.User = new ClaimsPrincipal(identity);
        return context;
    }

    private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}
