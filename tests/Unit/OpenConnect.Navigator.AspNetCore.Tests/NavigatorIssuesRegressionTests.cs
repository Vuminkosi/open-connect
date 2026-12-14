using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.Core;
using OpenConnect.Navigator;
using OpenConnect.Navigator.AspNetCore;
using OpenConnect.Navigator.AspNetCore.Outbox;
using OpenConnect.Navigator.Operational.Durable;
using Xunit;

namespace OpenConnect.Navigator.AspNetCore.Tests;

public sealed class NavigatorIssuesRegressionTests
{
    private const string Tenant = "01ARZ3NDEKTSV4RRFFQ69G5FAV";
    private const string PrincipalA = "01ARZ3NDEKTSV4RRFFQ69G5FAW";
    private const string PrincipalB = "01ARZ3NDEKTSV4RRFFQ69G5FAX";

    #region Issue #64: Principal capability claims

    [Fact]
    public async Task CapabilityGatedTarget_AuthorizedPrincipalCanListCommandAndExecute()
    {
        var store = new NavigatorMemoryStore();
        var registry = new NavigatorTargetRegistry();
        var ctx = Context(Tenant, PrincipalA, capabilities: ["billing.write"]);
        var sessionId = await CreateSessionAsync(store, ctx);
        RegisterTarget(registry, Tenant, PrincipalA, "billing-btn", [NavigatorActionType.Fill], ["billing.write"]);

        var targets = await InvokeEndpointAsync("Targets", "home", ctx, registry);
        Assert.Equal(200, targets.StatusCode);
        Assert.Single(targets.Json.RootElement.EnumerateArray());

        var cmd = new NavigatorCommand("cmd-cap-1", sessionId, 1, "idem-cap-1", 1, NavigatorActionType.Fill, "billing-btn", 1, new { value = "ok" });
        var pending = await InvokeEndpointAsync("Command", sessionId, new CommandRequest(cmd), ctx, store, registry);
        Assert.Equal(428, pending.StatusCode);

        var approve = await InvokeEndpointAsync("Approval", sessionId, new ApprovalRequest(cmd.CommandId, CommandGrant.ComputeArgsHash(cmd.Args)), ctx, store);
        Assert.Equal(200, approve.StatusCode);

        var exec = await InvokeEndpointAsync("ExecuteApproved", sessionId, cmd.CommandId, ctx, store, registry);
        Assert.Equal(200, exec.StatusCode);
        Assert.Equal("succeeded", exec.Json.RootElement.GetProperty("receipt").GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task CapabilityGatedTarget_MissingClaimDeniedOnAllEndpointsAndRevocationHonoured()
    {
        var store = new NavigatorMemoryStore();
        var registry = new NavigatorTargetRegistry();
        var ctxWithCap = Context(Tenant, PrincipalA, capabilities: ["billing.write"]);
        var ctxWithoutCap = Context(Tenant, PrincipalA);
        var ctxOtherPrincipal = Context(Tenant, PrincipalB, capabilities: ["billing.write"]);

        var sessionId = await CreateSessionAsync(store, ctxWithCap);
        RegisterTarget(registry, Tenant, PrincipalA, "billing-btn", [NavigatorActionType.Fill], ["billing.write"]);

        // Without claim: omitted from Targets, 403 on Command.
        var targetsNoCap = await InvokeEndpointAsync("Targets", "home", ctxWithoutCap, registry);
        Assert.Equal(200, targetsNoCap.StatusCode);
        Assert.Empty(targetsNoCap.Json.RootElement.EnumerateArray());

        var cmd = new NavigatorCommand("cmd-cap-2", sessionId, 1, "idem-cap-2", 1, NavigatorActionType.Fill, "billing-btn", 1, new { value = "ok" });
        var deniedCmd = await InvokeEndpointAsync("Command", sessionId, new CommandRequest(cmd), ctxWithoutCap, store, registry);
        Assert.Equal(403, deniedCmd.StatusCode);

        // Cross-principal: 404 even when holding the capability claim.
        var crossPrincipalCmd = await InvokeEndpointAsync("Command", sessionId, new CommandRequest(cmd), ctxOtherPrincipal, store, registry);
        Assert.Equal(404, crossPrincipalCmd.StatusCode);

        // Submit and approve with claim, then revoke claim before ExecuteApproved -> 403.
        var pending = await InvokeEndpointAsync("Command", sessionId, new CommandRequest(cmd), ctxWithCap, store, registry);
        Assert.Equal(428, pending.StatusCode);
        var approve = await InvokeEndpointAsync("Approval", sessionId, new ApprovalRequest(cmd.CommandId, CommandGrant.ComputeArgsHash(cmd.Args)), ctxWithCap, store);
        Assert.Equal(200, approve.StatusCode);

        var revokedExec = await InvokeEndpointAsync("ExecuteApproved", sessionId, cmd.CommandId, ctxWithoutCap, store, registry);
        Assert.Equal(403, revokedExec.StatusCode);
    }

    #endregion

    #region Issue #65: Tours persistence and event emission

    [Fact]
    public async Task TourEndpoint_PersistsTourTransitionsStateAndEmitsScopedEvent()
    {
        INavigatorSessionStore store = new NavigatorMemoryStore();
        var ctxA = Context(Tenant, PrincipalA);
        var ctxB = Context(Tenant, PrincipalB);
        var options = Options.Create(new NavigatorOptions());
        var sessionId = await CreateSessionAsync(store, ctxA);

        var validPlan = new NavigatorTourPlan("tour-1", 1, [new NavigatorTourStep(NavigatorTourStepType.Explain, TargetId: "t1")], "home");
        var accepted = await InvokeEndpointAsync("Tour", sessionId, validPlan, ctxA, store, options);
        Assert.Equal(202, accepted.StatusCode);
        Assert.Single(store.GetTours(sessionId, Tenant, PrincipalA));

        // Session state reflects running.
        var sessionRes = await InvokeEndpointAsync("Get", sessionId, ctxA, store);
        Assert.Equal(200, sessionRes.StatusCode);
        Assert.Equal("running", sessionRes.Json.RootElement.GetProperty("state").GetString());

        // Event visible to owning tenant/principal only.
        var eventsA = await InvokeEventsAsync(sessionId, store, ctxA);
        Assert.Equal(200, eventsA.StatusCode);
        var tourEvent = Assert.Single(eventsA.Json.RootElement.EnumerateArray());
        Assert.Equal("navigator.session.tour-accepted", tourEvent.GetProperty("type").GetString());
        Assert.Equal("tour-1", tourEvent.GetProperty("metadata").GetProperty("tourId").GetString());

        // Wrong principal gets 404 on Tour and Events.
        var wrongPrincipalTour = await InvokeEndpointAsync("Tour", sessionId, validPlan, ctxB, store, options);
        Assert.Equal(404, wrongPrincipalTour.StatusCode);
        var wrongPrincipalEvents = await InvokeEventsAsync(sessionId, store, ctxB);
        Assert.Equal(404, wrongPrincipalEvents.StatusCode);

        // Invalid / over-limit tour returns 400 validation problem.
        var invalidPlan = new NavigatorTourPlan("", 1, [], "home");
        var invalidRes = await InvokeEndpointAsync("Tour", sessionId, invalidPlan, ctxA, store, options);
        Assert.Equal(400, invalidRes.StatusCode);
    }

    #endregion

    #region Issue #114: Session state machine wired into AspNetCore host

    [Fact]
    public async Task SessionStateMachine_TransitionsAcrossCreatePendingApproveExecuteAndExpiry()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 14, 6, 0, 0, TimeSpan.Zero));
        var store = new NavigatorMemoryStore(clock, TimeSpan.FromMinutes(10));
        var registry = new NavigatorTargetRegistry();
        var ctx = Context(Tenant, PrincipalA);
        var ctxOther = Context(Tenant, PrincipalB);

        var created = await InvokeEndpointAsync("Create", new CreateSessionRequest("client-1", "home"), ctx, store);
        Assert.Equal(201, created.StatusCode);
        AssertSessionContract(created.Json.RootElement);
        Assert.Equal("created", created.Json.RootElement.GetProperty("state").GetString());
        var sessionId = created.Json.RootElement.GetProperty("sessionId").GetString()!;

        // Cross-principal read returns 404.
        var crossGet = await InvokeEndpointAsync("Get", sessionId, ctxOther, store);
        Assert.Equal(404, crossGet.StatusCode);

        // Mutation command -> 428 and state becomes awaiting-approval.
        RegisterTarget(registry, Tenant, PrincipalA, "save-btn", [NavigatorActionType.Fill], []);
        var cmd = new NavigatorCommand("cmd-state-1", sessionId, 1, "idem-state-1", 1, NavigatorActionType.Fill, "save-btn", 1, new { value = "v" });
        var pending = await InvokeEndpointAsync("Command", sessionId, new CommandRequest(cmd), ctx, store, registry);
        Assert.Equal(428, pending.StatusCode);

        var awaitingGet = await InvokeEndpointAsync("Get", sessionId, ctx, store);
        Assert.Equal(200, awaitingGet.StatusCode);
        AssertSessionContract(awaitingGet.Json.RootElement);
        Assert.Equal("awaiting-approval", awaitingGet.Json.RootElement.GetProperty("state").GetString());

        // Approve and execute -> state returns to running.
        var approved = await InvokeEndpointAsync("Approval", sessionId, new ApprovalRequest(cmd.CommandId, CommandGrant.ComputeArgsHash(cmd.Args)), ctx, store);
        Assert.Equal(200, approved.StatusCode);
        var executed = await InvokeEndpointAsync("ExecuteApproved", sessionId, cmd.CommandId, ctx, store, registry);
        Assert.Equal(200, executed.StatusCode);

        var runningGet = await InvokeEndpointAsync("Get", sessionId, ctx, store);
        Assert.Equal(200, runningGet.StatusCode);
        AssertSessionContract(runningGet.Json.RootElement);
        Assert.Equal("running", runningGet.Json.RootElement.GetProperty("state").GetString());

        // Advance past SessionTtl -> state becomes expired and new commands are rejected (409).
        clock.Advance(TimeSpan.FromMinutes(11));
        var expiredGet = await InvokeEndpointAsync("Get", sessionId, ctx, store);
        Assert.Equal(200, expiredGet.StatusCode);
        AssertSessionContract(expiredGet.Json.RootElement);
        Assert.Equal("expired", expiredGet.Json.RootElement.GetProperty("state").GetString());

        var cmdAfterExpiry = new NavigatorCommand("cmd-state-2", sessionId, 2, "idem-state-2", 1, NavigatorActionType.Fill, "save-btn", 1, new { value = "v" });
        var rejected = await InvokeEndpointAsync("Command", sessionId, new CommandRequest(cmdAfterExpiry), ctx, store, registry);
        Assert.Equal(409, rejected.StatusCode);
    }

    [Fact]
    public async Task CustomSessionStore_WorksWithoutImplementingDefaultInterfaceMembers()
    {
        INavigatorSessionStore custom = new MinimalCustomSessionStore();
        var ctx = Context(Tenant, PrincipalA);
        var created = await InvokeEndpointAsync("Create", new CreateSessionRequest("client", "home"), ctx, custom);
        Assert.Equal(201, created.StatusCode);
        AssertSessionContract(created.Json.RootElement);
        Assert.Equal("created", created.Json.RootElement.GetProperty("state").GetString());
    }

    #endregion

    #region Issue #89: Receipts, events, durable adapter, startup check, eviction

    [Fact]
    public async Task LowRiskCommand_PersistsReceiptReplaysSameIdAndEmitsEvents()
    {
        var store = new NavigatorMemoryStore();
        var registry = new NavigatorTargetRegistry();
        var ctx = Context(Tenant, PrincipalA);
        var sessionId = await CreateSessionAsync(store, ctx);
        RegisterTarget(registry, Tenant, PrincipalA, "nav-link", [NavigatorActionType.Navigate], []);

        var cmd = new NavigatorCommand("cmd-nav-1", sessionId, 1, "idem-nav-1", 1, NavigatorActionType.Navigate, "nav-link", 1, new { route = "/next" });
        var first = await InvokeEndpointAsync("Command", sessionId, new CommandRequest(cmd), ctx, store, registry);
        Assert.Equal(200, first.StatusCode);
        var firstReceiptId = first.Json.RootElement.GetProperty("receipt").GetProperty("receiptId").GetString()!;

        // Replay with identical idempotency key returns the stored receiptId.
        var second = await InvokeEndpointAsync("Command", sessionId, new CommandRequest(cmd), ctx, store, registry);
        Assert.Equal(200, second.StatusCode);
        Assert.Equal(firstReceiptId, second.Json.RootElement.GetProperty("receipt").GetProperty("receiptId").GetString());

        // Same idempotency key with different args -> 409 Conflict.
        var conflicting = cmd with { Args = new { route = "/different" } };
        var conflictRes = await InvokeEndpointAsync("Command", sessionId, new CommandRequest(conflicting), ctx, store, registry);
        Assert.Equal(409, conflictRes.StatusCode);

        // Events endpoint observes command.executed.
        var events = await InvokeEventsAsync(sessionId, store, ctx);
        Assert.Equal(200, events.StatusCode);
        var types = events.Json.RootElement.EnumerateArray().Select(e => e.GetProperty("type").GetString()).ToArray();
        Assert.Contains("command.executed", types);
    }

    [Fact]
    public async Task DurableNavigatorSessionStore_PersistsAcrossRestartAndTriggersCommitHook()
    {
        var operational = new InMemoryDurableOperationalStore();
        var backing = new InMemoryDurableNavigatorStore(operational);
        var committed = new List<NavigatorEvent>();
        var services = new ServiceCollection()
            .AddSingleton<IDurableNavigatorStore>(backing)
            .AddSingleton<INavigatorCommitHook>(new RecordingCommitHook(committed))
            .BuildServiceProvider();
        var committing = new CommittingDurableNavigatorStore(services, services.GetRequiredService<INavigatorCommitHook>());

        INavigatorSessionStore beforeRestart = new DurableNavigatorSessionStore(committing);
        Assert.True(beforeRestart.IsDurable);

        var registry = new NavigatorTargetRegistry();
        var ctx = Context(Tenant, PrincipalA);
        var sessionId = await CreateSessionAsync(beforeRestart, ctx);
        RegisterTarget(registry, Tenant, PrincipalA, "edit-field", [NavigatorActionType.Fill], []);

        var cmd = new NavigatorCommand("cmd-dur-1", sessionId, 1, "idem-dur-1", 1, NavigatorActionType.Fill, "edit-field", 1, new { value = "hello" });
        var pending = await InvokeEndpointAsync("Command", sessionId, new CommandRequest(cmd), ctx, beforeRestart, registry);
        Assert.Equal(428, pending.StatusCode);
        var approve = await InvokeEndpointAsync("Approval", sessionId, new ApprovalRequest(cmd.CommandId, CommandGrant.ComputeArgsHash(cmd.Args)), ctx, beforeRestart);
        Assert.Equal(200, approve.StatusCode);
        var executed = await InvokeEndpointAsync("ExecuteApproved", sessionId, cmd.CommandId, ctx, beforeRestart, registry);
        Assert.Equal(200, executed.StatusCode);
        var receiptId = executed.Json.RootElement.GetProperty("receipt").GetProperty("receiptId").GetString()!;

        // Simulate host restart with a new DurableNavigatorSessionStore over the same backing IDurableNavigatorStore.
        INavigatorSessionStore afterRestart = new DurableNavigatorSessionStore(committing);
        var recoveredSession = await InvokeEndpointAsync("Get", sessionId, ctx, afterRestart);
        Assert.Equal(200, recoveredSession.StatusCode);
        Assert.Equal("running", recoveredSession.Json.RootElement.GetProperty("state").GetString());

        var recoveredReceipt = afterRestart.GetReceipt(Tenant, PrincipalA, "idem-dur-1", DateTimeOffset.UtcNow);
        Assert.NotNull(recoveredReceipt);
        Assert.Equal(receiptId, recoveredReceipt!.ReceiptId);

        var recoveredEvents = await InvokeEventsAsync(sessionId, afterRestart, ctx);
        Assert.Equal(200, recoveredEvents.StatusCode);
        var eventTypes = recoveredEvents.Json.RootElement.EnumerateArray().Select(e => e.GetProperty("type").GetString()!).ToArray();
        Assert.Equal(["command.pending", "command.approved", "command.executed"], eventTypes);
        Assert.Equal(3, committed.Count);
    }

    [Fact]
    public async Task NonDevelopmentStartupCheck_WarnsByDefaultAndFailsWhenRequireDurableStoreIsTrue()
    {
        var warnLogs = new List<string>();
        var warnProvider = BuildHostServices(Environments.Production, requireDurable: false, registerDurableStore: false, warnLogs);
        var warnCheck = GetDurabilityCheck(warnProvider);
        await warnCheck.StartAsync(CancellationToken.None);
        Assert.Contains(warnLogs, msg => msg.Contains("IsDurable == false", StringComparison.Ordinal));

        var failProvider = BuildHostServices(Environments.Production, requireDurable: true, registerDurableStore: false, []);
        var failCheck = GetDurabilityCheck(failProvider);
        await Assert.ThrowsAsync<InvalidOperationException>(() => failCheck.StartAsync(CancellationToken.None));

        var durableProvider = BuildHostServices(Environments.Production, requireDurable: true, registerDurableStore: true, []);
        var durableCheck = GetDurabilityCheck(durableProvider);
        await durableCheck.StartAsync(CancellationToken.None);

        var devProvider = BuildHostServices(Environments.Development, requireDurable: true, registerDurableStore: false, []);
        var devCheck = GetDurabilityCheck(devProvider);
        await devCheck.StartAsync(CancellationToken.None);
    }

    [Fact]
    public void MemoryStore_EvictsExpiredAndConsumedPendingCommandsAndGrants()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 14, 6, 0, 0, TimeSpan.Zero));
        var memoryStore = new NavigatorMemoryStore(clock, TimeSpan.FromHours(1));
        INavigatorSessionStore store = memoryStore;
        var session = store.Create(Tenant, PrincipalA, "client", "home");
        var expiredCmd = new NavigatorCommand("cmd-exp", session.Id, 1, "idem-exp", 1, NavigatorActionType.Fill, "t", 1, new { value = "a" });
        Assert.True(store.AddPending(session.Id, expiredCmd, Tenant, PrincipalA, clock.GetUtcNow().AddMinutes(1)));
        Assert.Equal(1, GetPendingCount(memoryStore));

        clock.Advance(TimeSpan.FromMinutes(2));
        store.EvictExpired(clock.GetUtcNow());
        Assert.Equal(0, GetPendingCount(memoryStore));
    }

    #endregion

    private static IHostedService GetDurabilityCheck(IServiceProvider provider) =>
        provider.GetServices<IHostedService>().Single(s => s.GetType().Name == "NavigatorStoreDurabilityStartupCheck");

    private static int GetPendingCount(NavigatorMemoryStore store) =>
        (int)typeof(NavigatorMemoryStore).GetProperty("PendingCommandCount", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;

    private static IServiceProvider BuildHostServices(string envName, bool requireDurable, bool registerDurableStore, List<string> warnings)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IHostEnvironment>(new FakeHostEnvironment(envName));
        services.AddLogging(builder => builder.AddProvider(new CapturingLoggerProvider(warnings)));
        services.AddOpenConnect();
        services.AddOpenConnectNavigator(o => o.RequireDurableStore = requireDurable);
        if (registerDurableStore)
        {
            services.AddSingleton<IDurableOperationalStore, InMemoryDurableOperationalStore>();
            services.AddSingleton<IDurableNavigatorStore, InMemoryDurableNavigatorStore>();
            services.AddDurableNavigatorSessionStore();
        }
        return services.BuildServiceProvider();
    }

    private static async Task<string> CreateSessionAsync(INavigatorSessionStore store, HttpContext context)
    {
        var res = await InvokeEndpointAsync("Create", new CreateSessionRequest("client", "home"), context, store);
        Assert.Equal(201, res.StatusCode);
        return res.Json.RootElement.GetProperty("sessionId").GetString()!;
    }

    private static void RegisterTarget(NavigatorTargetRegistry registry, string tenant, string principal,
        string targetId, IEnumerable<NavigatorActionType> actions, IEnumerable<string> capabilities)
    {
        var descriptor = new NavigatorTargetDescriptor(NavigatorTargetRegistry.CurrentSchemaVersion, targetId, "component", 1,
            targetId, "Description", "home", actions.ToHashSet(), capabilities.ToHashSet(StringComparer.Ordinal), "public");
        registry.Register(descriptor, tenant, principal, 1);
    }

    private static DefaultHttpContext Context(string tenant, string principal, IEnumerable<string>? capabilities = null)
    {
        var claims = new List<Claim>
        {
            new("tenant_id", tenant),
            new(ClaimTypes.NameIdentifier, principal),
            new("sub", principal)
        };
        if (capabilities is not null)
        {
            foreach (var cap in capabilities)
                claims.Add(new Claim("capability", cap));
        }

        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test")),
            RequestServices = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider()
        };
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static async Task<(int StatusCode, JsonDocument Json)> InvokeEndpointAsync(string name, params object[] args)
    {
        var method = typeof(NavigatorEndpoints).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!;
        var result = (IResult)method.Invoke(null, args)!;
        var context = args.OfType<HttpContext>().Single();
        context.Response.Body.Position = 0;
        context.Response.Body.SetLength(0);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        var json = context.Response.Body.Length == 0
            ? JsonDocument.Parse("null")
            : await JsonDocument.ParseAsync(context.Response.Body);
        return (context.Response.StatusCode, json);
    }

    private static async Task<(int StatusCode, JsonDocument Json)> InvokeEventsAsync(string id, INavigatorSessionStore store, HttpContext context)
    {
        var method = typeof(NavigatorEndpoints).GetMethod("Events", BindingFlags.NonPublic | BindingFlags.Static)!;
        var delivery = new NavigatorWsDeliveryAdapter(new NavigatorWsProjector());
        var task = (Task<IResult>)method.Invoke(null, [id, (long?)0, context, store, delivery, null])!;
        var result = await task;
        context.Response.Body.Position = 0;
        context.Response.Body.SetLength(0);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        var json = context.Response.Body.Length == 0
            ? JsonDocument.Parse("null")
            : await JsonDocument.ParseAsync(context.Response.Body);
        return (context.Response.StatusCode, json);
    }

    private static void AssertSessionContract(JsonElement value)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "contracts", "navigator", "v1", "session.json")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        using var schema = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory!.FullName, "contracts", "navigator", "v1", "session.json")));
        var required = schema.RootElement.GetProperty("required").EnumerateArray().Select(x => x.GetString()!).ToHashSet(StringComparer.Ordinal);
        var properties = schema.RootElement.GetProperty("properties");
        var actual = value.EnumerateObject().Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        Assert.True(required.IsSubsetOf(actual));
        Assert.True(actual.IsSubsetOf(properties.EnumerateObject().Select(x => x.Name).ToHashSet(StringComparer.Ordinal)));
        var allowedStates = properties.GetProperty("state").GetProperty("enum").EnumerateArray().Select(x => x.GetString()).ToHashSet(StringComparer.Ordinal);
        Assert.Contains(value.GetProperty("state").GetString(), allowedStates);
    }

    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class RecordingCommitHook(List<NavigatorEvent> target) : INavigatorCommitHook
    {
        public Task AfterCommitAsync(string sessionId, IReadOnlyList<NavigatorEvent> committedEvents, CancellationToken cancellationToken = default)
        {
            target.AddRange(committedEvents);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "TestHost";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    private sealed class CapturingLoggerProvider(List<string> warnings) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(warnings);
        public void Dispose() { }
    }

    private sealed class CapturingLogger(List<string> warnings) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
                warnings.Add(formatter(state, exception));
        }
    }

    private sealed class MinimalCustomSessionStore : INavigatorSessionStore
    {
        private readonly Dictionary<string, NavigatorSession> _sessions = new(StringComparer.Ordinal);
        public bool IsDurable => false;
        public NavigatorSession? Get(string id, string tenant, string principal) =>
            _sessions.TryGetValue(id, out var s) && s.Tenant == tenant && s.Principal == principal ? s : null;
        public NavigatorSession Create(string tenant, string principal, string clientInstance, string routeId)
        {
            var s = new NavigatorSession(Ulid.NewUlid().ToString(), tenant, principal, clientInstance, routeId);
            _sessions[s.Id] = s;
            return s;
        }
        public bool AddPending(string id, NavigatorCommand command, string tenant, string principal, DateTimeOffset expiresAt) => false;
        public bool ApprovePending(string id, string commandId, string digest, string tenant, string principal, DateTimeOffset now) => false;
        public NavigatorCommand? ConsumeApproved(string id, string commandId, string tenant, string principal, DateTimeOffset now) => null;
        public CommandGrant? IssueGrant(string id, NavigatorCommand command, string tenant, string principal, NavigatorRegisteredTarget target, DateTimeOffset now) => null;
        public bool Execute(string id, NavigatorCommand command, CommandGrant grant, DateTimeOffset now) => false;
        public IReadOnlyList<NavigatorEvent> Events(string id, long after) => [];
    }
}
