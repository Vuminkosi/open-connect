using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Abstractions;
using OpenConnect.Privacy.Policy;
using OpenConnect.Privacy.Rules;
using OpenConnect.Privacy.Tokenization;
using Xunit;

namespace OpenConnect.Privacy.Tests;

public sealed class TokenVaultEvictionAndBoundTests
{
    private static PrivacyScope CreateScope(string purpose = "redaction") =>
        new(new TenantId(Ulid.NewUlid()), new PrincipalId(Ulid.NewUlid()), new SessionId(Ulid.NewUlid()), purpose);

    [Fact]
    public async Task ExpiredUnresolvedTokensAreEvictedByTimerWithoutResolve()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        using var vault = new TokenVault(
            RandomNumberGenerator.GetBytes(32),
            clock,
            maxEntries: 100,
            sweepInterval: TimeSpan.FromSeconds(10));

        var scope = CreateScope();
        for (var i = 0; i < 25; i++)
            await vault.StoreAsync($"user{i}@example.com", "EMAIL", scope, TimeSpan.FromSeconds(5));

        Assert.Equal(25, vault.Count);

        // Advance past both TTL (5s) and sweep interval (10s) without calling ResolveAsync or StoreAsync.
        clock.Advance(TimeSpan.FromSeconds(11));

        Assert.Equal(0, vault.Count);
    }

    [Fact]
    public async Task CapacityLimitFailsClosedWhenUnexpiredAndReclaimsExpiredEntriesOnStore()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        using var vault = new TokenVault(
            RandomNumberGenerator.GetBytes(32),
            clock,
            maxEntries: 3,
            sweepInterval: TimeSpan.FromHours(1));

        var scope = CreateScope();
        var t1 = await vault.StoreAsync("a@example.com", "EMAIL", scope, TimeSpan.FromSeconds(10));
        var t2 = await vault.StoreAsync("b@example.com", "EMAIL", scope, TimeSpan.FromSeconds(10));
        var t3 = await vault.StoreAsync("c@example.com", "EMAIL", scope, TimeSpan.FromMinutes(5));

        Assert.Equal(3, vault.Count);

        // Capacity reached with all entries unexpired -> fail closed.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => vault.StoreAsync("d@example.com", "EMAIL", scope, TimeSpan.FromSeconds(10)).AsTask());
        Assert.Contains("privacy_token_vault_capacity_exceeded", ex.Message, StringComparison.Ordinal);
        Assert.Equal(3, vault.Count);

        // PolicyEngine + RulesSecurityDetector must fail closed (Block) rather than leaking unprotected content.
        var detector = new RulesSecurityDetector(vault);
        var engine = new PolicyEngine(detector);
        var egress = new EgressContext(scope.Tenant, scope.Principal, scope.Session, EgressDestination.ExternalModel);
        var blocked = await engine.EvaluateAsync("Email d@example.com", egress, FirewallMode.StrictLocal, enabled: true);
        Assert.False(blocked.Allowed);
        Assert.Null(blocked.SanitizedContent);
        Assert.Equal(SecurityPolicyAction.Block, blocked.Action);
        Assert.Equal("detector_failure", blocked.Reason);

        // Advance past TTL of t1 and t2 (10s) without hitting the 1-hour timer; opportunistic sweep on StoreAsync reclaims them.
        clock.Advance(TimeSpan.FromSeconds(15));
        var t4 = await vault.StoreAsync("d@example.com", "EMAIL", scope, TimeSpan.FromMinutes(5));
        Assert.Equal(2, vault.Count);
        Assert.Null(await vault.ResolveAsync(t1, scope));
        Assert.Null(await vault.ResolveAsync(t2, scope));
        Assert.Equal("c@example.com", await vault.ResolveAsync(t3, scope));
        Assert.Equal("d@example.com", await vault.ResolveAsync(t4, scope));
    }

    [Fact]
    public async Task ConcurrentStoreResolveAndPurgeNeverExceedsMaxEntries()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero));
        const int cap = 50;
        using var vault = new TokenVault(
            RandomNumberGenerator.GetBytes(32),
            clock,
            maxEntries: cap,
            sweepInterval: TimeSpan.FromMinutes(1));

        var scope = CreateScope();
        var succeeded = 0;
        var rejected = 0;

        var tasks = Enumerable.Range(0, 120).Select(i => Task.Run(async () =>
        {
            try
            {
                var token = await vault.StoreAsync($"user{i}@example.com", "EMAIL", scope, TimeSpan.FromMinutes(5));
                Interlocked.Increment(ref succeeded);
                var resolved = await vault.ResolveAsync(token, scope);
                Assert.Equal($"user{i}@example.com", resolved);
            }
            catch (InvalidOperationException ex) when (ex.Message.Contains("privacy_token_vault_capacity_exceeded", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref rejected);
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        Assert.Equal(cap, succeeded);
        Assert.Equal(70, rejected);
        Assert.Equal(cap, vault.Count);

        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal(0, vault.Count);
    }

    [Fact]
    public void EnsureHostPrivacyServicesWiresMaxVaultEntriesAndRejectsNonPositive()
    {
        var services = new ServiceCollection();
        services.EnsureHostPrivacyServices(o => o.MaxVaultEntries = 7);
        using var provider = services.BuildServiceProvider();
        var vault = Assert.IsType<TokenVault>(provider.GetRequiredService<ITokenVault>());
        Assert.Equal(7, vault.MaxEntries);

        var invalidServices = new ServiceCollection();
        invalidServices.EnsureHostPrivacyServices(o => o.MaxVaultEntries = 0);
        using var invalidProvider = invalidServices.BuildServiceProvider();
        Assert.Throws<ArgumentOutOfRangeException>(() => invalidProvider.GetRequiredService<IPrivacyFirewall>());
    }

    private sealed class ManualTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        private readonly List<ManualTimer> _timers = [];
        private readonly object _gate = new();

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
                return _now;
        }

        public void Advance(TimeSpan delta)
        {
            List<ManualTimer> due;
            lock (_gate)
            {
                _now = _now.Add(delta);
                due = _timers.Where(t => !t.Disposed && t.NextFire <= _now).ToList();
            }

            foreach (var timer in due)
                timer.Fire(_now);
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(callback, state, GetUtcNow().Add(dueTime), period);
            lock (_gate)
                _timers.Add(timer);
            return timer;
        }

        private sealed class ManualTimer(TimerCallback callback, object? state, DateTimeOffset nextFire, TimeSpan period) : ITimer
        {
            public DateTimeOffset NextFire { get; private set; } = nextFire;
            public bool Disposed { get; private set; }

            public void Fire(DateTimeOffset now)
            {
                if (Disposed)
                    return;
                NextFire = period > TimeSpan.Zero ? now.Add(period) : DateTimeOffset.MaxValue;
                callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan newPeriod)
            {
                if (Disposed)
                    return false;
                return true;
            }

            public void Dispose() => Disposed = true;
            public ValueTask DisposeAsync()
            {
                Disposed = true;
                return ValueTask.CompletedTask;
            }
        }
    }
}
