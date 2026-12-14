using System.Text.Json;
using OpenConnect.Abstractions;
using OpenConnect.Tools;
using Xunit;

namespace OpenConnect.Tools.Tests;

/// <summary>
/// Reusable contract tests for any <see cref="IToolApprovalLedger"/> implementation (in-memory or durable).
/// </summary>
public abstract class ToolApprovalLedgerContractTests
{
    protected abstract IToolApprovalLedger CreateLedger(TimeProvider timeProvider);

    [Fact]
    public async Task SingleUse_And_ReplayRejection_Contract()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        var ledger = CreateLedger(clock);
        var expiresAt = clock.GetUtcNow().AddMinutes(5);

        Assert.True(await ledger.TryConsumeAsync("approval-1", expiresAt, clock.GetUtcNow()));
        Assert.False(await ledger.TryConsumeAsync("approval-1", expiresAt, clock.GetUtcNow()));
        Assert.False(ledger.TryConsume("approval-1", expiresAt, clock.GetUtcNow()));
    }

    [Fact]
    public async Task ExpiredApproval_IsRejected_Contract()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        var ledger = CreateLedger(clock);
        var now = clock.GetUtcNow();

        Assert.False(await ledger.TryConsumeAsync("expired-1", now, now));
        Assert.False(await ledger.TryConsumeAsync("expired-2", now.AddSeconds(-1), now));
    }

    [Fact]
    public async Task ConcurrentDoubleConsume_AdmitsExactlyOne_Contract()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        var ledger = CreateLedger(clock);
        var now = clock.GetUtcNow();
        var expiresAt = now.AddMinutes(5);

        var tasks = Enumerable.Range(0, 16)
            .Select(_ => Task.Run(async () => await ledger.TryConsumeAsync("race-id", expiresAt, now)))
            .ToArray();

        var results = await Task.WhenAll(tasks);
        Assert.Equal(1, results.Count(r => r));
    }

    protected sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }
}

public sealed class InMemoryToolApprovalLedgerContractTests : ToolApprovalLedgerContractTests
{
    protected override IToolApprovalLedger CreateLedger(TimeProvider timeProvider) =>
        new InMemoryToolApprovalLedger(timeProvider);
}

public sealed class ToolApprovalLedgerTests : IDisposable
{
    private static readonly AgentId Agent = new("agent");
    private static readonly ToolId Tool = new("sensitive_op");
    private static readonly PrincipalId Principal = new(Ulid.NewUlid());
    private static readonly TenantId Tenant = new(Ulid.NewUlid());
    private static readonly TaskId TaskId = new(Ulid.NewUlid());
    private const string Schema = """{"type":"object","properties":{"q":{"type":"string"}},"required":["q"],"additionalProperties":false}""";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"oc-ledger-tests-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    public void InMemoryLedger_EvictsExpiredEntries_LeavingZeroRetained()
    {
        var clock = new FakeClock(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        var ledger = new InMemoryToolApprovalLedger(clock);
        var auth = new ToolAuthorizationService(new AllowAllPolicy(), clock, ledger);
        var request = new ToolAccessRequest(Agent, Tool, Principal, Tenant, TaskId);
        using var args = JsonDocument.Parse("""{"q":"hello"}""");

        const int count = 25;
        for (var i = 0; i < count; i++)
        {
            var approval = auth.CreateApproval(request, args.RootElement, TimeSpan.FromSeconds(30));
            Assert.True(auth.ConsumeApproval(approval, request, args.RootElement));
        }

        Assert.Equal(count, ledger.Count);

        clock.Advance(TimeSpan.FromSeconds(31));
        var evicted = ledger.PurgeExpired();

        Assert.Equal(count, evicted);
        Assert.Equal(0, ledger.Count);
    }

    [Fact]
    public async Task ReplayOfConsumedUnexpiredApproval_Fails_And_ExpiredApproval_FailsViaExpiry()
    {
        var clock = new FakeClock(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        var auth = new ToolAuthorizationService(new AllowAllPolicy(), clock);
        var request = new ToolAccessRequest(Agent, Tool, Principal, Tenant, TaskId);
        using var args = JsonDocument.Parse("""{"q":"hello"}""");

        var approval = auth.CreateApproval(request, args.RootElement, TimeSpan.FromMinutes(1));
        Assert.True(await auth.ConsumeApprovalAsync(approval, request, args.RootElement));
        // Unexpired replay fails
        Assert.False(await auth.ConsumeApprovalAsync(approval, request, args.RootElement));

        var expiring = auth.CreateApproval(request, args.RootElement, TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(6));
        // Expired approval fails without ever being consumed
        Assert.False(await auth.ConsumeApprovalAsync(expiring, request, args.RootElement));
    }

    [Fact]
    public async Task ConcurrentDoubleConsume_ViaAuthorizationService_AdmitsExactlyOne()
    {
        var clock = new FakeClock(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        var auth = new ToolAuthorizationService(new AllowAllPolicy(), clock);
        var request = new ToolAccessRequest(Agent, Tool, Principal, Tenant, TaskId);
        using var args = JsonDocument.Parse("""{"q":"hello"}""");
        var approval = auth.CreateApproval(request, args.RootElement, TimeSpan.FromMinutes(5));

        var attempts = Enumerable.Range(0, 16)
            .Select(_ => Task.Run(async () => await auth.ConsumeApprovalAsync(approval, request, args.RootElement)))
            .ToArray();

        var results = await Task.WhenAll(attempts);
        Assert.Equal(1, results.Count(r => r));
    }

    [Fact]
    public async Task BudgetDenial_ConsumesSingleUseApproval_PreventingReplay()
    {
        var clock = new FakeClock(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        var auth = new ToolAuthorizationService(new AllowAllPolicy(), clock);
        var catalog = new ToolCatalog(auth);
        var invoked = 0;
        catalog.Register(
            new ToolRegistration(
                new ToolDescriptor(Tool, "SensitiveOp", Agent),
                Schema,
                (args, _) => { invoked++; return ValueTask.FromResult(args.Clone()); },
                RequiresApproval: true),
            [Agent]);

        var broker = new ToolBroker(catalog, auth);
        var request = new ToolAccessRequest(Agent, Tool, Principal, Tenant, TaskId);
        using var args = JsonDocument.Parse("""{"q":"hello"}""");
        var approval = auth.CreateApproval(request, args.RootElement, TimeSpan.FromMinutes(5));

        // Budget reservation denies the call before tool execution.
        var denied = await Assert.ThrowsAsync<ToolAuthorizationException>(async () =>
            await broker.InvokeAsync(request, args.RootElement, approval, tryReserveToolCall: () => false));
        Assert.Equal(ErrorCodes.ToolNotAllowed, denied.ErrorCode);
        Assert.Equal(0, invoked);

        // Because the single-use approval was consumed before budget reservation, replaying it fails with ApprovalRequired.
        var replay = await Assert.ThrowsAsync<ToolAuthorizationException>(async () =>
            await broker.InvokeAsync(request, args.RootElement, approval, tryReserveToolCall: () => true));
        Assert.Equal(ErrorCodes.ApprovalRequired, replay.ErrorCode);
        Assert.Equal(0, invoked);
    }

    [Fact]
    public async Task DurableLedger_PreventsToolApprovalReplay_AcrossSimulatedHostRestart()
    {
        Directory.CreateDirectory(_tempDir);
        var ledgerPath = Path.Combine(_tempDir, "approvals.ledger");
        var clock = new FakeClock(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        var request = new ToolAccessRequest(Agent, Tool, Principal, Tenant, TaskId);
        using var args = JsonDocument.Parse("""{"q":"restart-safe"}""");

        // Host instance 1 issues and consumes the approval.
        var ledger1 = new FileBackedToolApprovalLedger(ledgerPath);
        var auth1 = new ToolAuthorizationService(new AllowAllPolicy(), clock, ledger1);
        var approval = auth1.CreateApproval(request, args.RootElement, TimeSpan.FromMinutes(10));
        Assert.True(await auth1.ConsumeApprovalAsync(approval, request, args.RootElement));

        // Simulated host restart: brand-new ledger and ToolAuthorizationService reading the same durable backing file.
        var ledger2 = new FileBackedToolApprovalLedger(ledgerPath);
        var auth2 = new ToolAuthorizationService(new AllowAllPolicy(), clock, ledger2);
        Assert.False(await auth2.ConsumeApprovalAsync(approval, request, args.RootElement));
    }

    private sealed class AllowAllPolicy : IToolAccessPolicy
    {
        public ValueTask<bool> IsAllowedAsync(ToolAccessRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(true);
    }

    private sealed class FakeClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    /// <summary>Minimal durable file-backed ledger demonstrating restart-surviving single-use enforcement.</summary>
    private sealed class FileBackedToolApprovalLedger(string path) : IToolApprovalLedger
    {
        private readonly object _gate = new();

        public bool TryConsume(string approvalId, DateTimeOffset expiresAt, DateTimeOffset utcNow)
        {
            if (expiresAt <= utcNow)
                return false;

            lock (_gate)
            {
                var entries = File.Exists(path)
                    ? File.ReadAllLines(path)
                        .Select(line => line.Split('|'))
                        .Where(parts => parts.Length == 2 && DateTimeOffset.TryParse(parts[1], out var exp) && exp > utcNow)
                        .ToDictionary(parts => parts[0], parts => parts[1], StringComparer.Ordinal)
                    : new Dictionary<string, string>(StringComparer.Ordinal);

                if (entries.ContainsKey(approvalId))
                    return false;

                entries[approvalId] = expiresAt.ToString("O");
                File.WriteAllLines(path, entries.Select(kvp => $"{kvp.Key}|{kvp.Value}"));
                return true;
            }
        }

        public ValueTask<bool> TryConsumeAsync(string approvalId, DateTimeOffset expiresAt, DateTimeOffset utcNow, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(TryConsume(approvalId, expiresAt, utcNow));
        }
    }
}
