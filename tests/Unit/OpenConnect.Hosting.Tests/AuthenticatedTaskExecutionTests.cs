using System.Net;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Hosting.AspNetCore;
using OpenConnect.Hosting.AspNetCore.Execution;
using OpenConnect.Privacy;
using Xunit;

namespace OpenConnect.Hosting.Tests;

public sealed class AuthenticatedTaskExecutionTests
{
    private const string Tenant = "01ARZ3NDEKTSV4RRFFQ69G5FAV";
    private const string Principal = "01ARZ3NDEKTSV4RRFFQ69G5FAW";

    [Fact]
    public async Task Missing_executor_or_authorizer_fails_closed()
    {
        var app = Build(registerExecutor: false);
        var response = await Submit(app, "key", "message");
        Assert.Equal(503, response.Status);
        Assert.Empty(app.Services.GetRequiredService<InMemoryTaskStore>().All());
        await app.DisposeAsync();
    }

    [Fact]
    public async Task Identical_retry_is_not_dispatched_twice_and_changed_body_conflicts()
    {
        var executor = new ControlledExecutor();
        var app = Build(executor);
        var one = await Submit(app, "key", "same");
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var two = await Submit(app, "key", "same");
        var conflict = await Submit(app, "key", "different");
        Assert.Equal(202, one.Status);
        Assert.Equal(one.Location, two.Location);
        Assert.Equal(409, conflict.Status);
        Assert.Equal(1, executor.Calls);
        executor.Release.TrySetResult();
        await app.DisposeAsync();
    }

    [Fact]
    public async Task Worker_uses_claim_identity_and_executor_failure_is_not_success()
    {
        var executor = new ControlledExecutor { Failure = new InvalidOperationException("private detail") };
        var app = Build(executor);
        var tenant = new TenantId(Ulid.Parse(Tenant));
        var principal = new PrincipalId(Ulid.Parse(Principal));
        var session = app.Services.GetRequiredService<InMemorySessionStore>().Create(tenant, principal);
        var response = await Submit(app, "key", "message", session.Id.Value.ToString());
        Assert.Equal(202, response.Status);
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        executor.Release.TrySetResult();
        await WaitForState(app, response.Location, AgentRunState.Failed);
        Assert.Equal(tenant, executor.Last!.TenantId);
        Assert.Equal(principal, executor.Last.PrincipalId);
        Assert.Equal(session.Id, executor.Last.SessionId);
        await app.DisposeAsync();
    }

    [Fact]
    public async Task TaskRetainsAuthenticatedGrantAndRejectsCrossApplicationIdempotencyReuse()
    {
        var executor = new ControlledExecutor();
        var app = Build(executor);
        var cloudId = Guid.NewGuid();
        var tenant = CloudTenantIdentity.ToHostTenantId(cloudId);
        var expiry = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();
        ClaimsPrincipal Identity(string application) => new(new ClaimsIdentity([
            new Claim("tenant_id", tenant.Value.ToString()), new Claim(ClaimTypes.NameIdentifier, Principal),
            new Claim("cloud_tenant_id", cloudId.ToString("D")), new Claim("application_id", application),
            new Claim("token_id", "token-1"), new Claim("scope", "docs.assistant"),
            new Claim("device_id", "device-1"), new Claim("exp", expiry.ToString(System.Globalization.CultureInfo.InvariantCulture))
        ], "test"));
        try
        {
            var first = await Submit(app, "same-key", "message", identity: Identity("app-a"));
            await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(202, first.Status);
            Assert.Equal(new HostTaskAuthorization(cloudId, "app-a", "token-1", "device-1", "docs.assistant",
                DateTimeOffset.FromUnixTimeSeconds(expiry)), executor.Last!.Authorization);
            var retry = await Submit(app, "same-key", "message", identity: Identity("app-a"));
            var crossApplication = await Submit(app, "same-key", "message", identity: Identity("app-b"));
            Assert.Equal(first.Location, retry.Location);
            Assert.Equal(409, crossApplication.Status);
            Assert.Equal(1, executor.Calls);
        }
        finally { executor.Release.TrySetResult(); await app.DisposeAsync(); }
    }

    [Fact]
    public void GrantCaptureRejectsAmbiguousOrMismatchedClaims()
    {
        var cloudId = Guid.NewGuid();
        var tenant = CloudTenantIdentity.ToHostTenantId(cloudId);
        var subject = new PrincipalId(Ulid.Parse(Principal));
        var claims = new List<Claim> { new("tenant_id", tenant.Value.ToString()), new(ClaimTypes.NameIdentifier, Principal),
            new("cloud_tenant_id", cloudId.ToString("D")), new("application_id", "app-a"), new("token_id", "token-1"),
            new("scope", "docs.assistant"), new("exp", DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture)) };
        ClaimsPrincipal Identity() => new(new ClaimsIdentity(claims, "test"));
        Assert.NotNull(HostTaskAuthorizationCapture.Capture(Identity(), tenant, subject));
        claims.Add(new Claim("application_id", "app-b"));
        Assert.Null(HostTaskAuthorizationCapture.Capture(Identity(), tenant, subject));
        claims.RemoveAt(claims.Count - 1);
        Assert.Null(HostTaskAuthorizationCapture.Capture(Identity(), new TenantId(Ulid.NewUlid()), subject));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Worker_does_not_publish_terminal_event_when_durable_state_did_not_match(bool executorFails, bool returnDifferentState)
    {
        var executor = new ControlledExecutor { Failure = executorFails ? new InvalidOperationException("fixture") : null };
        var attempted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var app = Build(executor, configureServices: services => services.AddSingleton<ITaskLifecycleStore>(provider =>
            new RejectedTerminalLifecycleStore(provider.GetRequiredService<InMemoryTaskStore>(), attempted, returnDifferentState)));
        try
        {
            var tenant = new TenantId(Ulid.Parse(Tenant));
            var principal = new PrincipalId(Ulid.Parse(Principal));
            var session = app.Services.GetRequiredService<InMemorySessionStore>().Create(tenant, principal);
            var accepted = await Submit(app, "terminal-race", "message", session.Id.Value.ToString());
            Assert.Equal(202, accepted.Status);
            await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            executor.Release.TrySetResult();
            await attempted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var taskId = Ulid.Parse(accepted.Location.Split('/').Last());
            var active = app.Services.GetRequiredService<ExecutionRuntimeState>().Active;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (active.ContainsKey(taskId))
                await Task.Delay(10, timeout.Token);
            await app.StopAsync();
            Assert.DoesNotContain(app.Services.GetRequiredService<InMemorySessionStore>().GetEvents(session.Id.Value, 0),
                item => item.Type is "task.completed" or "task.failed" or "task.cancelled");
        }
        finally
        {
            executor.Release.TrySetResult();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Capacity_rejection_does_not_create_task()
    {
        var executor = new ControlledExecutor();
        var app = Build(executor, capacity: 1, workers: 1, maxRetainedTasks: 3);
        var first = await Submit(app, "one", "message");
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // The sole worker is busy; fill the sole queue slot, then reject the next request.
        var second = await Submit(app, "two", "message");
        Assert.Equal(202, second.Status);
        Assert.Equal(503, (await Submit(app, "three", "message")).Status);
        Assert.Equal(2, app.Services.GetRequiredService<InMemorySessionStore>().Count);
        executor.Release.TrySetResult();
        await WaitForState(app, second.Location, AgentRunState.Completed);
        Assert.Equal(202, (await Submit(app, "three", "message")).Status);
        Assert.Equal(3, app.Services.GetRequiredService<InMemoryTaskStore>().All().Count);
        await app.DisposeAsync();
    }

    [Fact]
    public async Task Full_queue_rejects_before_durable_task_or_session_writes()
    {
        var executor = new ControlledExecutor();
        var sessions = new CountingSessions();
        var tasks = new CountingTasks();
        var app = Build(executor, capacity: 1, configureServices: services =>
        {
            services.AddSingleton<ISessionStore>(sessions);
            services.AddSingleton<ITaskStore>(tasks);
            services.AddSingleton<IOpenConnectPersistenceUnitOfWork, InlineUnitOfWork>();
        });
        try
        {
            Assert.Equal(202, (await Submit(app, "one", "message")).Status);
            await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(202, (await Submit(app, "two", "message")).Status);
            Assert.Equal(503, (await Submit(app, "three", "message")).Status);
            Assert.Equal(2, sessions.Writes);
            Assert.Equal(2, tasks.Writes);
        }
        finally { executor.Release.TrySetResult(); await app.DisposeAsync(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Durable_store_unavailability_returns_503_and_removes_local_work(bool failLookup)
    {
        var executor = new ControlledExecutor();
        var app = Build(executor, configureServices: services =>
        {
            services.AddSingleton<ISessionStore>(new CountingSessions());
            services.AddSingleton<ITaskStore>(new UnavailableTasks(failLookup));
            services.AddSingleton<IOpenConnectPersistenceUnitOfWork, InlineUnitOfWork>();
        });
        try
        {
            Assert.Equal(503, (await Submit(app, "one", "message")).Status);
            Assert.Empty(app.Services.GetRequiredService<InMemoryTaskStore>().All());
            Assert.Equal(0, app.Services.GetRequiredService<InMemorySessionStore>().Count);
            Assert.Equal(0, executor.Calls);
        }
        finally { executor.Release.TrySetResult(); await app.DisposeAsync(); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Caller_cancellation_wrapped_by_storage_error_remains_cancellation(bool failLookup)
    {
        using var cancellation = new CancellationTokenSource();
        var executor = new ControlledExecutor();
        var app = Build(executor, configureServices: services =>
        {
            services.AddSingleton<ISessionStore>(new CountingSessions());
            services.AddSingleton<ITaskStore>(new CancelingTasks(cancellation, failLookup));
            services.AddSingleton<IOpenConnectPersistenceUnitOfWork, InlineUnitOfWork>();
        });
        try
        {
            var dispatcher = app.Services.GetRequiredService<IHostTaskExecutionDispatcher>();
            var tenant = new TenantId(Ulid.Parse(Tenant));
            var principal = new PrincipalId(Ulid.Parse(Principal));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await dispatcher.AcceptAsync(new TaskRequest("one", "message", null), "one", "fingerprint", tenant, principal, cancellation.Token));
            Assert.Empty(app.Services.GetRequiredService<InMemoryTaskStore>().All());
            Assert.Equal(0, app.Services.GetRequiredService<InMemorySessionStore>().Count);
        }
        finally { executor.Release.TrySetResult(); await app.DisposeAsync(); }
    }

    [Fact]
    public async Task Shutdown_cancels_an_inflight_persistence_admission()
    {
        var executor = new ControlledExecutor();
        var sessions = new CountingSessions();
        var tasks = new BlockingTasks();
        var app = Build(executor, capacity: 1, configureServices: services =>
        {
            services.AddSingleton<ISessionStore>(sessions);
            services.AddSingleton<ITaskStore>(tasks);
            services.AddSingleton<IOpenConnectPersistenceUnitOfWork, InlineUnitOfWork>();
        });
        try
        {
            var admission = Task.Run(() => Submit(app, "one", "message"));
            await tasks.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var shutdownStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var shutdown = Task.Run(async () => { shutdownStarted.TrySetResult(); await app.StopAsync(); });
            await shutdownStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(503, (await admission.WaitAsync(TimeSpan.FromSeconds(5))).Status);
            executor.Release.TrySetResult();
            await shutdown.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, tasks.Writes);
            Assert.Empty(app.Services.GetRequiredService<InMemoryTaskStore>().All());
            Assert.Equal(0, app.Services.GetRequiredService<InMemorySessionStore>().Count);
        }
        finally
        {
            tasks.Release.TrySetResult();
            executor.Release.TrySetResult();
            await app.DisposeAsync();
        }
    }

    private sealed class InlineUnitOfWork : IOpenConnectPersistenceUnitOfWork
    {
        public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken cancellationToken = default) => work(cancellationToken);
    }

    private sealed class CountingSessions : ISessionStore
    {
        public int Writes { get; private set; }
        public Task<OpenConnect.Abstractions.Persistence.SessionRecord?> GetAsync(SessionId sessionId, TenantId tenantId, PrincipalId principalId, CancellationToken ct = default) => Task.FromResult<OpenConnect.Abstractions.Persistence.SessionRecord?>(null);
        public Task<OpenConnect.Abstractions.Persistence.SessionRecord> UpsertAsync(OpenConnect.Abstractions.Persistence.SessionRecord record, CancellationToken ct = default) { Writes++; return Task.FromResult(record); }
    }

    private sealed class CountingTasks : ITaskStore
    {
        public int Writes { get; private set; }
        public Task<TaskRecord> AcceptAsync(TaskAcceptance acceptance, CancellationToken cancellationToken = default)
        {
            Writes++;
            return Task.FromResult(new TaskRecord(acceptance.TaskId, acceptance.TenantId, acceptance.PrincipalId, AgentRunState.Accepted));
        }
        public Task<TaskRecord?> GetAsync(TaskId taskId, CancellationToken cancellationToken = default) => Task.FromResult<TaskRecord?>(null);
        public Task<TaskRecord?> GetByIdempotencyKeyAsync(string clientTaskId, TenantId tenant, PrincipalId principal, CancellationToken cancellationToken = default) => Task.FromResult<TaskRecord?>(null);
    }

    private sealed class BlockingTasks : ITaskStore
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Writes { get; private set; }
        public async Task<TaskRecord> AcceptAsync(TaskAcceptance acceptance, CancellationToken cancellationToken = default)
        {
            Writes++;
            Started.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
            return new TaskRecord(acceptance.TaskId, acceptance.TenantId, acceptance.PrincipalId, AgentRunState.Accepted);
        }
        public Task<TaskRecord?> GetAsync(TaskId taskId, CancellationToken cancellationToken = default) => Task.FromResult<TaskRecord?>(null);
        public Task<TaskRecord?> GetByIdempotencyKeyAsync(string clientTaskId, TenantId tenant, PrincipalId principal, CancellationToken cancellationToken = default) => Task.FromResult<TaskRecord?>(null);
    }

    private sealed class UnavailableTasks(bool failLookup) : ITaskStore
    {
        public Task<TaskRecord> AcceptAsync(TaskAcceptance acceptance, CancellationToken cancellationToken = default) => throw new IOException("test storage unavailable");
        public Task<TaskRecord?> GetAsync(TaskId taskId, CancellationToken cancellationToken = default) => Task.FromResult<TaskRecord?>(null);
        public Task<TaskRecord?> GetByIdempotencyKeyAsync(string clientTaskId, TenantId tenant, PrincipalId principal, CancellationToken cancellationToken = default) =>
            failLookup ? throw new IOException("test storage unavailable") : Task.FromResult<TaskRecord?>(null);
    }

    private sealed class CancelingTasks(CancellationTokenSource cancellation, bool failLookup) : ITaskStore
    {
        public Task<TaskRecord> AcceptAsync(TaskAcceptance acceptance, CancellationToken cancellationToken = default)
        {
            cancellation.Cancel();
            throw new IOException("wrapped cancellation");
        }
        public Task<TaskRecord?> GetAsync(TaskId taskId, CancellationToken cancellationToken = default) => Task.FromResult<TaskRecord?>(null);
        public Task<TaskRecord?> GetByIdempotencyKeyAsync(string clientTaskId, TenantId tenant, PrincipalId principal, CancellationToken cancellationToken = default)
        {
            if (!failLookup)
                return Task.FromResult<TaskRecord?>(null);
            cancellation.Cancel();
            throw new IOException("wrapped cancellation");
        }
    }

    [Fact]
    public async Task Queued_cancellation_publishes_one_terminal_event_before_queue_drains()
    {
        var executor = new ControlledExecutor();
        var app = Build(executor, capacity: 2);
        try
        {
            var sessions = app.Services.GetRequiredService<InMemorySessionStore>();
            var session = sessions.Create(new TenantId(Ulid.Parse(Tenant)), new PrincipalId(Ulid.Parse(Principal)));
            await Submit(app, "running", "first");
            await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var queued = await Submit(app, "queued", "second", session.Id.Value.ToString());
            var id = Ulid.Parse(queued.Location.Split('/').Last());
            var dispatcher = app.Services.GetRequiredService<IHostTaskExecutionDispatcher>();

            var cancelled = await dispatcher.CancelAsync(id, CancellationToken.None);
            Assert.Equal(AgentRunState.Cancelled, cancelled!.State);
            Assert.Single(sessions.GetEvents(session.Id.Value, 0), item => item.Type == "task.cancelled");

            executor.Release.TrySetResult();
            await app.StopAsync();
            Assert.Single(sessions.GetEvents(session.Id.Value, 0), item => item.Type == "task.cancelled");
            Assert.Equal(1, executor.Calls);
        }
        finally
        {
            executor.Release.TrySetResult();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Cancellation_during_authorization_publishes_one_terminal_event()
    {
        var executor = new ControlledExecutor();
        var authorizer = new BlockingAuthorizer();
        var app = Build(executor, authorizer: authorizer);
        try
        {
            var sessions = app.Services.GetRequiredService<InMemorySessionStore>();
            var session = sessions.Create(new TenantId(Ulid.Parse(Tenant)), new PrincipalId(Ulid.Parse(Principal)));
            var accepted = await Submit(app, "auth-cancel", "message", session.Id.Value.ToString());
            var id = Ulid.Parse(accepted.Location.Split('/').Last());
            await authorizer.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await app.Services.GetRequiredService<IHostTaskExecutionDispatcher>().CancelAsync(id, CancellationToken.None);
            await WaitForState(app, accepted.Location, AgentRunState.Cancelled);
            await app.StopAsync();
            Assert.Single(sessions.GetEvents(session.Id.Value, 0), item => item.Type == "task.cancelled");
            Assert.Equal(0, executor.Calls);
        }
        finally
        {
            executor.Release.TrySetResult();
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Retained_limit_rejects_new_tasks_but_preserves_retry_and_conflict_after_completion()
    {
        var executor = new ControlledExecutor();
        executor.Release.TrySetResult();
        var app = Build(executor, maxRetainedTasks: 1);
        var first = await Submit(app, "retained-one", "original");
        await WaitForState(app, first.Location, AgentRunState.Completed);

        var retry = await Submit(app, "retained-one", "original");
        var divergent = await Submit(app, "retained-one", "changed");
        var newTask = await Submit(app, "retained-two", "message");

        Assert.Equal(202, retry.Status);
        Assert.Equal(first.Location, retry.Location);
        Assert.Equal(409, divergent.Status);
        Assert.Equal(503, newTask.Status);
        Assert.Equal(1, executor.Calls);
        Assert.Single(app.Services.GetRequiredService<InMemoryTaskStore>().All());
        await app.DisposeAsync();
    }

    [Fact]
    public async Task Concurrent_identical_admissions_reserve_one_retained_task()
    {
        var executor = new ControlledExecutor();
        var app = Build(executor, maxRetainedTasks: 1);
        var submissions = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Submit(app, "parallel-key", "same")));

        Assert.All(submissions, response => Assert.Equal(202, response.Status));
        Assert.All(submissions, response => Assert.Equal(submissions[0].Location, response.Location));
        await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, executor.Calls);
        Assert.Single(app.Services.GetRequiredService<InMemoryTaskStore>().All());

        executor.Release.TrySetResult();
        await app.DisposeAsync();
    }

    [Fact]
    public async Task Cancellation_racing_executor_completion_returns_consistent_terminal_state()
    {
        var executor = new ControlledExecutor { BlockCancellationCallback = true };
        var terminalTransition = new TaskCompletionSource<TaskRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
        var app = Build(executor, lifecycleObserver: terminalTransition);
        try
        {
            var accepted = await Submit(app, "cancel-race", "message");
            await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var id = Ulid.Parse(accepted.Location.Split('/').Last());
            var dispatcher = app.Services.GetRequiredService<IHostTaskExecutionDispatcher>();

            // Cancel runs on its own task because its synchronous CTS callbacks intentionally block.
            var cancelTask = Task.Run(() => dispatcher.CancelAsync(id, CancellationToken.None));
            await executor.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
            executor.Release.TrySetResult(); // Executor completes while CTS.Cancel is still inside the held callback.
            Assert.Equal(AgentRunState.Cancelled, (await terminalTransition.Task.WaitAsync(TimeSpan.FromSeconds(5))).State);

            // The public host stop waits for worker cleanup; release the callback before awaiting either task.
            var stopTask = Task.Run(async () => await app.StopAsync());
            Assert.False(stopTask.IsCompleted);
            executor.ReleaseCancellationCallback.TrySetResult();
            var cancelResult = await cancelTask.WaitAsync(TimeSpan.FromSeconds(5));
            await stopTask.WaitAsync(TimeSpan.FromSeconds(5));
            var finalState = app.Services.GetRequiredService<InMemoryTaskStore>().Find(id)!.State;
            Assert.Equal(AgentRunState.Cancelled, finalState);
            Assert.Equal(finalState, cancelResult?.State);
        }
        finally
        {
            executor.Release.TrySetResult();
            executor.ReleaseCancellationCallback.TrySetResult();
            try
            { await app.DisposeAsync(); }
            finally { executor.DisposeCancellationRegistration(); }
        }
    }

    private static WebApplication Build(ControlledExecutor? executor = null, bool registerExecutor = true, int capacity = 4, int workers = 1, int maxRetainedTasks = 10_000, TaskCompletionSource<TaskRecord>? lifecycleObserver = null, IHostTaskExecutionAuthorizer? authorizer = null, Action<IServiceCollection>? configureServices = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        builder.Services.AddOpenConnectTaskExecution(o => { o.Capacity = capacity; o.WorkerConcurrency = workers; o.MaxRetainedTasks = maxRetainedTasks; });
        if (lifecycleObserver is not null)
            builder.Services.AddSingleton<ITaskLifecycleStore>(services => new ObservingLifecycleStore(services.GetRequiredService<InMemoryTaskStore>(), lifecycleObserver));
        builder.Services.AddSingleton(authorizer ?? new AllowAuthorizer());
        if (registerExecutor)
            builder.Services.AddSingleton<IHostTaskExecutor>(executor ?? new ControlledExecutor());
        configureServices?.Invoke(builder.Services);
        var app = builder.Build();
        app.MapOpenConnect();
        app.StartAsync().GetAwaiter().GetResult();
        return app;
    }

    private static async Task<(int Status, string Location)> Submit(WebApplication app, string key, string message, string? sessionId = null, ClaimsPrincipal? identity = null)
    {
        var body = $$"""{"clientTaskId":"{{key}}","message":"{{message}}","sessionId":{{(sessionId is null ? "null" : $"\"{sessionId}\"")}},"tenantId":"attacker-supplied-tenant"}""";
        var context = new DefaultHttpContext { RequestServices = app.Services };
        context.Request.Headers["Idempotency-Key"] = key;
        context.User = identity ?? new ClaimsPrincipal(new ClaimsIdentity([new Claim("tenant_id", Tenant), new Claim(ClaimTypes.NameIdentifier, Principal)], "test"));
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        context.Response.Body = new MemoryStream();
        var result = await OpenConnect.Hosting.AspNetCore.EndpointRouteBuilderExtensions.HandleCreateTaskAsync(context, new TaskRequest(key, message, sessionId), app.Services.GetRequiredService<InMemoryTaskStore>(), CancellationToken.None);
        await result.ExecuteAsync(context);
        return (context.Response.StatusCode, context.Response.Headers.Location.ToString());
    }

    private static async Task WaitForState(WebApplication app, string location, AgentRunState expected)
    {
        var id = Ulid.Parse(location.Split('/').Last());
        for (var i = 0; i < 100; i++)
        {
            if (app.Services.GetRequiredService<InMemoryTaskStore>().Find(id)?.State == expected)
                return;
            await Task.Delay(10);
        }
        Assert.Equal(expected, app.Services.GetRequiredService<InMemoryTaskStore>().Find(id)?.State);
    }

    private sealed class AllowAuthorizer : IHostTaskExecutionAuthorizer
    { public Task AuthorizeAsync(HostTaskExecution task, CancellationToken cancellationToken) => Task.CompletedTask; }

    private sealed class BlockingAuthorizer : IHostTaskExecutionAuthorizer
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task AuthorizeAsync(HostTaskExecution task, CancellationToken cancellationToken)
        {
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private sealed class ObservingLifecycleStore(ITaskLifecycleStore inner, TaskCompletionSource<TaskRecord> terminalTransition) : ITaskLifecycleStore
    {
        public async Task<TaskRecord?> TransitionAsync(TaskId taskId, TenantId tenantId, PrincipalId principalId, AgentRunState expectedState, AgentRunState newState, CancellationToken cancellationToken = default)
        {
            var result = await inner.TransitionAsync(taskId, tenantId, principalId, expectedState, newState, cancellationToken);
            if (result?.State is AgentRunState.Cancelled or AgentRunState.Completed or AgentRunState.Failed)
                terminalTransition.TrySetResult(result);
            return result;
        }
    }

    private sealed class RejectedTerminalLifecycleStore(InMemoryTaskStore inner, TaskCompletionSource attempted, bool returnDifferentState) : ITaskLifecycleStore
    {
        public Task<TaskRecord?> TransitionAsync(TaskId taskId, TenantId tenantId, PrincipalId principalId,
            AgentRunState expectedState, AgentRunState newState, CancellationToken cancellationToken = default)
        {
            if (newState is AgentRunState.Completed or AgentRunState.Failed)
            {
                if (expectedState == AgentRunState.Accepted)
                    return Task.FromResult<TaskRecord?>(null);
                attempted.TrySetResult();
                return Task.FromResult<TaskRecord?>(returnDifferentState
                    ? new(taskId, tenantId, principalId, AgentRunState.Running) : null);
            }
            return inner.TransitionAsync(taskId, tenantId, principalId, expectedState, newState, cancellationToken);
        }
    }

    private sealed class ControlledExecutor : IHostTaskExecutor
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public Exception? Failure;
        public bool BlockCancellationCallback;
        public readonly TaskCompletionSource ReleaseCancellationCallback = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource CancellationObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationTokenRegistration _cancellationRegistration;
        public HostTaskExecution? Last;
        public async Task ExecuteAsync(HostTaskExecution task, CancellationToken cancellationToken)
        {
            Last = task;
            Interlocked.Increment(ref Calls);
            Started.TrySetResult();
            if (BlockCancellationCallback)
                _cancellationRegistration = cancellationToken.Register(() =>
                {
                    CancellationObserved.TrySetResult();
                    ReleaseCancellationCallback.Task.GetAwaiter().GetResult();
                });
            await (BlockCancellationCallback ? Release.Task : Release.Task.WaitAsync(cancellationToken));
            if (Failure is not null)
                throw Failure;
        }

        public void DisposeCancellationRegistration() => _cancellationRegistration.Dispose();
    }
}
