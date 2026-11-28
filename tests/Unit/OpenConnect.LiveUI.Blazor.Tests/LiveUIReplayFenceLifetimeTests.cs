using OpenConnect.LiveUI.Blazor;
using Xunit;

namespace OpenConnect.LiveUI.Blazor.Tests;

public sealed class LiveUIReplayFenceLifetimeTests
{
    [Fact]
    public void ReplayFence_HandlesOver4096SequentialInteractionsWithBoundedMemory()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        var fence = new LiveUIInteractionReplayFence(clock, TimeSpan.FromMinutes(15), maxEntries: 4096);

        // Execute 5000 sequential interactions (> 4096 permanent cap that used to exhaust the circuit).
        for (var i = 0; i < 5000; i++)
        {
            var correlationId = Guid.NewGuid();
            Assert.True(fence.TryBegin("session-long", correlationId, out var outcome));
            Assert.Equal(LiveUIReplayFenceOutcome.Allowed, outcome);
            fence.Complete("session-long", correlationId);
        }

        Assert.True(fence.TrackedCount <= 4096);

        // Duplicate of a recent completed interaction is still fenced.
        var dupId = Guid.NewGuid();
        Assert.True(fence.TryBegin("session-long", dupId, out _));
        fence.Complete("session-long", dupId);
        Assert.False(fence.TryBegin("session-long", dupId, out var dupOutcome));
        Assert.Equal(LiveUIReplayFenceOutcome.Duplicate, dupOutcome);

        // After TTL expires, completed tombstones are reaped and the session stays clean.
        clock.Advance(TimeSpan.FromMinutes(16));
        var freshId = Guid.NewGuid();
        Assert.True(fence.TryBegin("session-long", freshId, out var afterTtl));
        Assert.Equal(LiveUIReplayFenceOutcome.Allowed, afterTtl);
        Assert.Equal(1, fence.TrackedCount);
    }

    [Fact]
    public void ReplayFence_EmitsExplicitCapacityExceededWhenAllEntriesAreInFlight()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 28, 12, 0, 0, TimeSpan.Zero));
        var fence = new LiveUIInteractionReplayFence(clock, TimeSpan.FromMinutes(15), maxEntries: 3);

        var c1 = Guid.NewGuid();
        var c2 = Guid.NewGuid();
        var c3 = Guid.NewGuid();
        Assert.True(fence.TryBegin("s1", c1, out _));
        Assert.True(fence.TryBegin("s1", c2, out _));
        Assert.True(fence.TryBegin("s1", c3, out _));

        // All 3 are in-flight -> explicit CapacityExceeded (not silent drop).
        Assert.False(fence.TryBegin("s1", Guid.NewGuid(), out var capOutcome));
        Assert.Equal(LiveUIReplayFenceOutcome.CapacityExceeded, capOutcome);

        // Completing one frees capacity for the next fresh interaction.
        fence.Complete("s1", c1);
        Assert.True(fence.TryBegin("s1", Guid.NewGuid(), out var allowed));
        Assert.Equal(LiveUIReplayFenceOutcome.Allowed, allowed);
    }

    private sealed class ManualClock(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _utcNow = initial;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow += delta;
    }
}
