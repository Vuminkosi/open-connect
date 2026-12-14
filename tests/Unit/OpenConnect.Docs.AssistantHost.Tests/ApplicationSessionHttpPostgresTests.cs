using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Agents.Execution;
using OpenConnect.Agents.Templates;
using OpenConnect.Core;
using OpenConnect.Docs.AssistantHost.Execution;
using OpenConnect.Docs.AssistantHost.Sessions;
using OpenConnect.Hosting.AspNetCore;
using OpenConnect.Hosting.AspNetCore.Execution;
using OpenConnect.Hosting.AspNetCore.Protection;
using OpenConnect.LiveUI.Hosting;
using OpenConnect.Persistence.EFCore.Context;
using OpenConnect.Persistence.EFCore.DependencyInjection;
using Xunit;

namespace OpenConnect.Docs.AssistantHost.Tests;

public sealed class ApplicationSessionHttpPostgresTests
{
    [ApplicationMigrationPostgresFact]
    public async Task ConcurrentTransactionalAndStandaloneAppendsSerializePerSession()
    {
        var applicationName = "oc-sequence-" + Guid.NewGuid().ToString("N");
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN"))
        { ApplicationName = applicationName }.ConnectionString;
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var session = new SessionId(Ulid.NewUlid());
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection,
            db => db.MigrationsAssembly(typeof(ProductionHostRegistration).Assembly.FullName)).Options;
        await using (var setup = new OpenConnectDbContext(options))
            await setup.Database.MigrateAsync();
        var blocker = new BlockEventInsert();
        await using var app = CreateHost(connection, tenant, principal, interceptor: blocker);
        await app.StartAsync();
        await using (var setup = app.Services.CreateAsyncScope())
            await setup.ServiceProvider.GetRequiredService<ISessionStore>().UpsertAsync(new(session, tenant, principal, 1));

        async Task<long> AppendAsync(string data, bool transactional)
        {
            await using var scope = app.Services.CreateAsyncScope();
            var journal = scope.ServiceProvider.GetRequiredService<IEventJournal>();
            var item = new EventRecord(session, 0, "message.delta", data);
            if (!transactional)
                return await journal.AppendAsync(item);
            var unit = scope.ServiceProvider.GetRequiredService<IOpenConnectPersistenceUnitOfWork>();
            return await unit.ExecuteAsync(ct => journal.AppendAsync(item, ct));
        }

        var first = AppendAsync("first", true);
        Task<long>? second = null;
        try
        {
            await blocker.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            second = AppendAsync("second", false);
            await using var observer = new NpgsqlConnection(connection);
            await observer.OpenAsync();
            await using var query = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE application_name = @app AND wait_event_type = 'Lock')", observer);
            query.Parameters.AddWithValue("app", applicationName);
            var waiting = false;
            for (var attempt = 0; attempt < 50 && !waiting; attempt++)
            {
                waiting = (bool)(await query.ExecuteScalarAsync())!;
                if (!waiting)
                    await Task.Delay(100);
            }
            Assert.True(waiting, "The second append did not wait for the session lock.");
            Assert.False(second.IsCompleted);
            blocker.Release.TrySetResult();
            Assert.Equal(1, await first.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(2, await second.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            blocker.Release.TrySetResult();
            await first.WaitAsync(TimeSpan.FromSeconds(5));
            if (second is not null)
                await second.WaitAsync(TimeSpan.FromSeconds(5));
        }
        await using var verify = app.Services.CreateAsyncScope();
        var replayed = new List<EventRecord>();
        await foreach (var item in verify.ServiceProvider.GetRequiredService<IEventJournal>().ReplayAsync(session))
            replayed.Add(item);
        Assert.Equal(new[] { "first", "second" }, replayed.Select(x => x.Data));
    }

    [ApplicationMigrationPostgresFact]
    public async Task TaskCancellationWaitsForInFlightDurableOutputCommit()
    {
        var applicationName = "oc-fence-" + Guid.NewGuid().ToString("N");
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN"))
        { ApplicationName = applicationName }.ConnectionString;
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var session = new SessionId(Ulid.NewUlid());
        var task = new TaskId(Ulid.NewUlid());
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection,
            db => db.MigrationsAssembly(typeof(ProductionHostRegistration).Assembly.FullName)).Options;
        await using (var setup = new OpenConnectDbContext(options))
            await setup.Database.MigrateAsync();
        var blocker = new BlockEventInsert();
        await using var app = CreateHost(connection, tenant, principal, interceptor: blocker);
        await app.StartAsync();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISessionStore>().UpsertAsync(new(session, tenant, principal, 1));
            await scope.ServiceProvider.GetRequiredService<ITaskStore>().AcceptAsync(
                new TaskAcceptance(task, tenant, principal, Guid.NewGuid().ToString("N")) { SessionId = session });
            await scope.ServiceProvider.GetRequiredService<ITaskLifecycleStore>().TransitionAsync(task, tenant, principal,
                AgentRunState.Accepted, AgentRunState.Running);
        }
        await using var outputScope = app.Services.CreateAsyncScope();
        var journal = Assert.IsAssignableFrom<IConditionalTaskEventJournal>(outputScope.ServiceProvider.GetRequiredService<IEventJournal>());
        var item = new EventRecord(session, 0, "message.delta", "{\"data\":\"safe\"}") { TaskId = task.Value.ToString() };
        var append = journal.AppendIfRunningAsync(item, tenant, principal);
        Task<TaskRecord?>? cancellation = null;
        var sawLockWait = false;
        try
        {
            await blocker.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await using var cancelScope = app.Services.CreateAsyncScope();
            cancellation = cancelScope.ServiceProvider.GetRequiredService<ITaskLifecycleStore>().TransitionAsync(
                task, tenant, principal, AgentRunState.Running, AgentRunState.Cancelled);
            await using var observer = new NpgsqlConnection(connection);
            await observer.OpenAsync();
            await using var query = new NpgsqlCommand("""
                SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE application_name = @app AND wait_event_type = 'Lock')
                """, observer);
            query.Parameters.AddWithValue("app", applicationName);
            for (var attempt = 0; attempt < 50 && !sawLockWait; attempt++)
            {
                sawLockWait = (bool)(await query.ExecuteScalarAsync())!;
                if (!sawLockWait)
                    await Task.Delay(100);
            }
            Assert.True(sawLockWait, "Cancellation did not wait for the task row lock.");
            Assert.False(cancellation.IsCompleted);
            blocker.Release.TrySetResult();
            Assert.True(await append.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(AgentRunState.Cancelled, (await cancellation.WaitAsync(TimeSpan.FromSeconds(5)))?.State);
        }
        finally
        {
            blocker.Release.TrySetResult();
            await append.WaitAsync(TimeSpan.FromSeconds(5));
        }
        await using var verify = app.Services.CreateAsyncScope();
        var replayed = new List<EventRecord>();
        await foreach (var value in verify.ServiceProvider.GetRequiredService<IEventJournal>().ReplayAsync(session))
            replayed.Add(value);
        Assert.Equal("message.delta", Assert.Single(replayed).Type);
        Assert.Equal(AgentRunState.Cancelled, (await verify.ServiceProvider.GetRequiredService<ITaskStore>().GetAsync(task))?.State);
    }

    [ApplicationMigrationPostgresFact]
    public async Task DurableOutputIsFencedByTaskStateAndOwnership()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN")!;
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var session = new SessionId(Ulid.NewUlid());
        var task = new TaskId(Ulid.NewUlid());
        var key = Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection,
            db => db.MigrationsAssembly(typeof(ProductionHostRegistration).Assembly.FullName)).Options;
        await using (var setup = new OpenConnectDbContext(options))
            await setup.Database.MigrateAsync();
        await using var app = CreateHost(connection, tenant, principal);
        await app.StartAsync();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<ISessionStore>().UpsertAsync(new(session, tenant, principal, 1));
            await scope.ServiceProvider.GetRequiredService<ITaskStore>().AcceptAsync(new TaskAcceptance(task, tenant, principal, key) { SessionId = session });
            await scope.ServiceProvider.GetRequiredService<ITaskLifecycleStore>().TransitionAsync(task, tenant, principal,
                AgentRunState.Accepted, AgentRunState.Running);
        }
        var item = new EventRecord(session, 0, "message.delta", "{\"data\":\"safe\"}") { TaskId = task.Value.ToString() };
        await using (var foreign = app.Services.CreateAsyncScope())
        {
            var journal = Assert.IsAssignableFrom<IConditionalTaskEventJournal>(foreign.ServiceProvider.GetRequiredService<IEventJournal>());
            Assert.False(await journal.AppendIfRunningAsync(item, new TenantId(Ulid.NewUlid()), principal));
            Assert.False(await journal.AppendIfRunningAsync(item, tenant, new PrincipalId(Ulid.NewUlid())));
        }
        await using var sql = new NpgsqlConnection(connection);
        await sql.OpenAsync();
        await using var transaction = await sql.BeginTransactionAsync();
        await using (var cancel = new NpgsqlCommand("""
            UPDATE openconnect."Tasks" SET "State" = 'Cancelled' WHERE "ClientTaskId" = @key AND "TenantScope" = @tenant
            """, sql, transaction))
        {
            cancel.Parameters.AddWithValue("key", key);
            cancel.Parameters.AddWithValue("tenant", tenant.Value.ToString());
            Assert.Equal(1, await cancel.ExecuteNonQueryAsync());
        }
        await using var scopeForAppend = app.Services.CreateAsyncScope();
        var guarded = Assert.IsAssignableFrom<IConditionalTaskEventJournal>(scopeForAppend.ServiceProvider.GetRequiredService<IEventJournal>());
        var append = guarded.AppendIfRunningAsync(item, tenant, principal);
        await transaction.CommitAsync();
        Assert.False(await append.WaitAsync(TimeSpan.FromSeconds(5)));
        await using var verify = app.Services.CreateAsyncScope();
        var replayed = new List<EventRecord>();
        await foreach (var value in verify.ServiceProvider.GetRequiredService<IEventJournal>().ReplayAsync(session))
            replayed.Add(value);
        Assert.Empty(replayed);
        Assert.Equal(AgentRunState.Cancelled, (await verify.ServiceProvider.GetRequiredService<ITaskStore>().GetAsync(task))?.State);
    }

    [ApplicationMigrationPostgresFact]
    public async Task MafTurnsRestoreProtectedNativeStateAcrossHostRestart()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN")!;
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection,
            db => db.MigrationsAssembly(typeof(ProductionHostRegistration).Assembly.FullName)).Options;
        await using (var setup = new OpenConnectDbContext(options))
            await setup.Database.MigrateAsync();
        var chat = new RecordingChatClient();
        var protection = new EphemeralDataProtectionProvider();
        SessionId session;
        await using (var first = CreateHost(connection, tenant, principal, chat: chat, protection: protection))
        {
            await first.StartAsync();
            using var client = new HttpClient { BaseAddress = Address(first) };
            using var created = await client.PostAsJsonAsync("/openconnect/v1/sessions", new { name = "test" });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            session = new SessionId(Ulid.Parse(created.Headers.Location!.ToString().Split('/')[^1]));
            await SubmitAndWaitAsync(client, session, "First conversation turn");
            await first.StopAsync();
        }
        await using (var second = CreateHost(connection, tenant, principal, chat: chat, protection: protection))
        {
            await second.StartAsync();
            using var client = new HttpClient { BaseAddress = Address(second) };
            await SubmitAndWaitAsync(client, session, "Second conversation turn");
            await using var scope = second.Services.CreateAsyncScope();
            var binding = new NativeAgentSessionBinding(session, tenant, principal, "documentation-assistant", "documentation-v1", "maf", "v1", "configured-provider");
            var record = await scope.ServiceProvider.GetRequiredService<INativeAgentSessionStore>().GetAsync(binding);
            Assert.NotNull(record);
            Assert.True(record.Version >= 2);
            Assert.DoesNotContain("First conversation turn", System.Text.Encoding.UTF8.GetString(record.GetCiphertextCopy()));
            var replies = new List<EventRecord>();
            await foreach (var item in scope.ServiceProvider.GetRequiredService<IEventJournal>().ReplayAsync(session))
                if (item.Type == "message.delta")
                    replies.Add(item);
            Assert.Equal(2, replies.Count);
            Assert.All(replies, item =>
            {
                using var payload = JsonDocument.Parse(item.Data);
                Assert.Equal("fixture reply", payload.RootElement.GetProperty("data").GetString());
                Assert.Equal(item.TaskId, payload.RootElement.GetProperty("taskId").GetString());
                Assert.True(CanonicalEventEndpointAdapter.TryToCanonical(item, Guid.NewGuid(), out _));
            });
            Assert.Equal(2, replies.Select(item => item.TaskId).Distinct().Count());
        }
        Assert.Equal(2, chat.Inputs.Count);
        Assert.Contains("First conversation turn", chat.Inputs[1], StringComparison.Ordinal);
        Assert.Contains("Second conversation turn", chat.Inputs[1], StringComparison.Ordinal);
    }

    private static async Task SubmitAndWaitAsync(HttpClient client, SessionId session, string message)
    {
        var key = Guid.NewGuid().ToString("N");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/openconnect/v1/tasks")
        { Content = JsonContent.Create(new { clientTaskId = key, message, sessionId = session.Value.ToString() }) };
        request.Headers.Add("Idempotency-Key", key);
        using var accepted = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            using var status = await client.GetAsync(accepted.Headers.Location!, timeout.Token);
            Assert.Equal(HttpStatusCode.OK, status.StatusCode);
            using var body = JsonDocument.Parse(await status.Content.ReadAsStringAsync(timeout.Token));
            var state = body.RootElement.GetProperty("state").GetString();
            if (string.Equals(state, "completed", StringComparison.OrdinalIgnoreCase))
                return;
            Assert.False(string.Equals(state, "failed", StringComparison.OrdinalIgnoreCase), "MAF task failed");
            await Task.Delay(20, timeout.Token);
        }
    }

    private sealed class RecordingChatClient : IChatClient
    {
        public List<string> Inputs { get; } = [];
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Inputs.Add(string.Join("\n", messages.Select(message => message.Text)));
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "fixture reply")));
        }
        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var result = await GetResponseAsync(messages, options, cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, result.Text);
        }
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    [ApplicationMigrationPostgresFact]
    public async Task LostConnectionDuringRestoredSessionLookupDoesNotAcceptTask()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN")!;
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var session = new SessionId(Ulid.NewUlid());
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection,
            db => db.MigrationsAssembly(typeof(ProductionHostRegistration).Assembly.FullName)).Options;
        await using (var setup = new OpenConnectDbContext(options))
            await setup.Database.MigrateAsync();
        await using (var seed = CreateHost(connection, tenant, principal))
        {
            await seed.StartAsync();
            await using var scope = seed.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ISessionStore>().UpsertAsync(new(session, tenant, principal, 1));
        }
        var killer = new TerminateReadConnection(connection, "Sessions");
        var executor = new TestExecutor();
        await using var app = CreateHost(connection, tenant, principal, executor, killer);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = Address(app) };
        var key = Guid.NewGuid().ToString("N");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/openconnect/v1/tasks")
        { Content = JsonContent.Create(new { clientTaskId = key, message = "test", sessionId = session.Value.ToString() }) };
        request.Headers.Add("Idempotency-Key", key);
        using var response = await client.SendAsync(request);
        Assert.True(killer.Terminated);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.False(executor.Started.Task.IsCompleted);
        Assert.Null(app.Services.GetRequiredService<InMemorySessionStore>().Get(session.Value));
    }

    [ApplicationMigrationPostgresFact]
    public async Task TaskSubmissionRestoresOwnedSessionAfterHostRestart()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN")!;
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection,
            db => db.MigrationsAssembly(typeof(ProductionHostRegistration).Assembly.FullName)).Options;
        await using (var setup = new OpenConnectDbContext(options))
            await setup.Database.MigrateAsync();
        SessionId sessionId;
        DateTimeOffset createdAt;
        await using (var first = CreateHost(connection, tenant, principal))
        {
            await first.StartAsync();
            using var client = new HttpClient { BaseAddress = Address(first) };
            using var response = await client.PostAsJsonAsync("/openconnect/v1/sessions", new { name = "test" });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            sessionId = new SessionId(Ulid.Parse(response.Headers.Location!.ToString().Split('/')[^1]));
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            createdAt = body.RootElement.GetProperty("createdAt").GetDateTimeOffset();
        }
        foreach (var (otherTenant, otherPrincipal) in new[]
                 { (new TenantId(Ulid.NewUlid()), principal), (tenant, new PrincipalId(Ulid.NewUlid())) })
        {
            await using var foreign = CreateHost(connection, otherTenant, otherPrincipal, new TestExecutor());
            await foreign.StartAsync();
            using var client = new HttpClient { BaseAddress = Address(foreign) };
            using var request = new HttpRequestMessage(HttpMethod.Post, "/openconnect/v1/tasks")
            { Content = JsonContent.Create(new { clientTaskId = Guid.NewGuid().ToString("N"), message = "test", sessionId = sessionId.Value.ToString() }) };
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("N"));
            using var denied = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            Assert.Null(foreign.Services.GetRequiredService<InMemorySessionStore>().Get(sessionId.Value));
        }
        var executor = new TestExecutor();
        await using var restarted = CreateHost(connection, tenant, principal, executor);
        await restarted.StartAsync();
        Assert.Null(restarted.Services.GetRequiredService<InMemorySessionStore>().Get(sessionId.Value));
        using var restartedClient = new HttpClient { BaseAddress = Address(restarted) };
        var key = Guid.NewGuid().ToString("N");
        using var submit = new HttpRequestMessage(HttpMethod.Post, "/openconnect/v1/tasks")
        { Content = JsonContent.Create(new { clientTaskId = key, message = "test", sessionId = sessionId.Value.ToString() }) };
        submit.Headers.Add("Idempotency-Key", key);
        using var accepted = await restartedClient.SendAsync(submit);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal(sessionId, (await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5))).SessionId);
        var restored = restarted.Services.GetRequiredService<InMemorySessionStore>().Get(sessionId.Value);
        Assert.NotNull(restored);
        Assert.True((restored.CreatedAt - createdAt).Duration() < TimeSpan.FromMilliseconds(1));
    }

    [ApplicationMigrationPostgresFact]
    public async Task AuthorizationFailurePersistsFailedTaskAndEventWithoutExecuting()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN")!;
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection,
            db => db.MigrationsAssembly(typeof(ProductionHostRegistration).Assembly.FullName)).Options;
        await using (var setup = new OpenConnectDbContext(options))
            await setup.Database.MigrateAsync();
        var executor = new TestExecutor();
        await using var app = CreateHost(connection, tenant, principal, executor, rejectAuthorization: true);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = Address(app) };
        var key = Guid.NewGuid().ToString("N");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/openconnect/v1/tasks")
        { Content = JsonContent.Create(new { clientTaskId = key, message = "test task" }) };
        request.Headers.Add("Idempotency-Key", key);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        TaskRecord? task;
        while (true)
        {
            await using var scope = app.Services.CreateAsyncScope();
            task = await scope.ServiceProvider.GetRequiredService<ITaskStore>().GetByIdempotencyKeyAsync(key, tenant, principal, timeout.Token);
            if (task?.State == AgentRunState.Failed)
                break;
            await Task.Delay(10, timeout.Token);
        }
        Assert.False(executor.Started.Task.IsCompleted);
        await using var sql = new NpgsqlConnection(connection);
        await sql.OpenAsync();
        await using var query = new NpgsqlCommand("""
            SELECT "EventType" FROM openconnect."Events" WHERE "TenantScope" = @tenant AND "TaskId" = @task ORDER BY "Sequence"
            """, sql);
        query.Parameters.AddWithValue("tenant", tenant.Value.ToString());
        query.Parameters.AddWithValue("task", task!.Id.Value.ToString());
        await using var reader = await query.ExecuteReaderAsync();
        var events = new List<string>();
        while (await reader.ReadAsync())
            events.Add(reader.GetString(0));
        Assert.Equal(new[] { "task.accepted", "task.failed" }, events);
    }

    [ApplicationMigrationPostgresFact]
    public async Task TaskEventsPersistWithTaskStateAcrossRestart()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN")!;
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection,
            db => db.MigrationsAssembly(typeof(ProductionHostRegistration).Assembly.FullName)).Options;
        await using (var setup = new OpenConnectDbContext(options))
            await setup.Database.MigrateAsync();
        var executor = new TestExecutor { Release = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        HostTaskExecution execution;
        await using (var first = CreateHost(connection, tenant, principal, executor))
        {
            try
            {
                await first.StartAsync();
                using var client = new HttpClient { BaseAddress = Address(first) };
                var key = Guid.NewGuid().ToString("N");
                using var request = new HttpRequestMessage(HttpMethod.Post, "/openconnect/v1/tasks")
                { Content = JsonContent.Create(new { clientTaskId = key, message = "test task" }) };
                request.Headers.Add("Idempotency-Key", key);
                using var response = await client.SendAsync(request);
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
                execution = await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
                executor.Release.TrySetResult();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (true)
                {
                    await using var scope = first.Services.CreateAsyncScope();
                    var current = await scope.ServiceProvider.GetRequiredService<ITaskStore>().GetAsync(execution.TaskId, timeout.Token);
                    if (current?.State == AgentRunState.Completed)
                        break;
                    await Task.Delay(10, timeout.Token);
                }
                await first.StopAsync();
            }
            finally { executor.Release.TrySetResult(); }
        }
        await using var second = CreateHost(connection, tenant, principal);
        await second.StartAsync();
        await using var verify = second.Services.CreateAsyncScope();
        var journal = verify.ServiceProvider.GetRequiredService<IEventJournal>();
        var events = new List<EventRecord>();
        await foreach (var item in journal.ReplayAsync(execution.SessionId))
            events.Add(item);
        Assert.Equal(new[] { "task.accepted", "task.running", "task.completed" }, events.Select(item => item.Type));
        Assert.All(events, item => Assert.Equal(execution.TaskId.Value.ToString(), item.TaskId));
        Assert.All(events, item => { Assert.NotNull(item.StoredEventId); Assert.NotNull(item.StoredOccurredAt); });
        Assert.Equal(events.Count, events.Select(item => item.StoredEventId).Distinct().Count());
        await using (var sql = new NpgsqlConnection(connection))
        {
            await sql.OpenAsync();
            await using var query = new NpgsqlCommand("""
                SELECT "EventId", "OccurredUtc" FROM openconnect."Events"
                WHERE "TenantScope" = @tenant AND "TaskId" = @task ORDER BY "Sequence"
                """, sql);
            query.Parameters.AddWithValue("tenant", tenant.Value.ToString());
            query.Parameters.AddWithValue("task", execution.TaskId.Value.ToString());
            await using var reader = await query.ExecuteReaderAsync();
            foreach (var item in events)
            {
                Assert.True(await reader.ReadAsync());
                Assert.Equal(reader.GetGuid(0), item.StoredEventId);
                Assert.Equal(new DateTimeOffset(reader.GetDateTime(1)), item.StoredOccurredAt);
            }
            Assert.False(await reader.ReadAsync());
        }
        Assert.Equal(new long[] { 1, 2, 3 }, events.Select(item => item.Sequence));
        Assert.Equal(AgentRunState.Completed, (await verify.ServiceProvider.GetRequiredService<ITaskStore>().GetAsync(execution.TaskId))?.State);
    }

    [ApplicationMigrationPostgresFact]
    public async Task LostPostgresConnectionDuringAcceptedEventRollsBackTaskAndSession()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN")!;
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection,
            db => db.MigrationsAssembly(typeof(ProductionHostRegistration).Assembly.FullName)).Options;
        await using (var setup = new OpenConnectDbContext(options))
            await setup.Database.MigrateAsync();
        var killer = new TerminateEventConnection(connection);
        await using var app = CreateHost(connection, tenant, principal, new TestExecutor(), killer);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = Address(app) };
        var key = Guid.NewGuid().ToString("N");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/openconnect/v1/tasks")
        { Content = JsonContent.Create(new { clientTaskId = key, message = "test task" }) };
        request.Headers.Add("Idempotency-Key", key);
        using var response = await client.SendAsync(request);
        Assert.True(killer.Terminated);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        await using var sql = new NpgsqlConnection(connection);
        await sql.OpenAsync();
        await using var query = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM openconnect."Sessions" WHERE "TenantScope" = @tenant),
                   (SELECT count(*) FROM openconnect."Tasks" WHERE "TenantScope" = @tenant),
                   (SELECT count(*) FROM openconnect."Events" WHERE "TenantScope" = @tenant)
            """, sql);
        query.Parameters.AddWithValue("tenant", tenant.Value.ToString());
        await using var reader = await query.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(0, reader.GetInt64(0));
        Assert.Equal(0, reader.GetInt64(1));
        Assert.Equal(0, reader.GetInt64(2));
    }

    [ApplicationMigrationPostgresFact]
    public async Task WorkerDoesNotPublishCompletionAfterCompetingPostgresFailure()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN")!;
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection,
            db => db.MigrationsAssembly(typeof(ProductionHostRegistration).Assembly.FullName)).Options;
        await using (var setup = new OpenConnectDbContext(options))
            await setup.Database.MigrateAsync();
        var executor = new TestExecutor { Release = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        await using var app = CreateHost(connection, tenant, principal, executor);
        try
        {
            await app.StartAsync();
            using var client = new HttpClient { BaseAddress = Address(app) };
            var key = Guid.NewGuid().ToString("N");
            using var request = new HttpRequestMessage(HttpMethod.Post, "/openconnect/v1/tasks")
            { Content = JsonContent.Create(new { clientTaskId = key, message = "test task" }) };
            request.Headers.Add("Idempotency-Key", key);
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var execution = await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var competing = await scope.ServiceProvider.GetRequiredService<ITaskLifecycleStore>().TransitionAsync(
                    execution.TaskId, tenant, principal, AgentRunState.Running, AgentRunState.Failed);
                Assert.Equal(AgentRunState.Failed, competing?.State);
            }
            // Wait for the worker to leave its active set, not merely for the executor to return.
            var runtimeType = typeof(IHostTaskExecutor).Assembly.GetType("OpenConnect.Hosting.AspNetCore.Execution.ExecutionRuntimeState", throwOnError: true)!;
            var runtime = app.Services.GetRequiredService(runtimeType);
            var active = (System.Collections.IDictionary)runtimeType.GetProperty("Active")!.GetValue(runtime)!;
            executor.Release.TrySetResult();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (active.Contains(execution.TaskId.Value))
                await Task.Delay(10, timeout.Token);
            var events = app.Services.GetRequiredService<InMemorySessionStore>().GetEvents(execution.SessionId.Value, 0);
            Assert.Contains(events, item => item.Type == "task.running");
            Assert.DoesNotContain(events, item => item.Type == "task.completed");
            await using var verify = app.Services.CreateAsyncScope();
            Assert.Equal(AgentRunState.Failed, (await verify.ServiceProvider.GetRequiredService<ITaskStore>().GetAsync(execution.TaskId))?.State);
        }
        finally { executor.Release.TrySetResult(); }
    }

    [ApplicationMigrationPostgresFact]
    public async Task ConcurrentPostgresTerminalTransitionsHaveOneWinner()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN")!;
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var session = new SessionId(Ulid.NewUlid());
        var task = new TaskId(Ulid.NewUlid());
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection,
            db => db.MigrationsAssembly(typeof(ProductionHostRegistration).Assembly.FullName)).Options;
        await using (var setup = new OpenConnectDbContext(options))
            await setup.Database.MigrateAsync();
        await using var app = CreateHost(connection, tenant, principal);
        await app.StartAsync();
        await using (var setup = app.Services.CreateAsyncScope())
        {
            await setup.ServiceProvider.GetRequiredService<ISessionStore>().UpsertAsync(new(session, tenant, principal, 1));
            await setup.ServiceProvider.GetRequiredService<ITaskStore>().AcceptAsync(
                new TaskAcceptance(task, tenant, principal, Guid.NewGuid().ToString("N")) { SessionId = session });
            var running = await setup.ServiceProvider.GetRequiredService<ITaskLifecycleStore>().TransitionAsync(
                task, tenant, principal, AgentRunState.Accepted, AgentRunState.Running);
            Assert.Equal(AgentRunState.Running, running?.State);
        }
        async Task<OpenConnect.Abstractions.TaskRecord?> TransitionAsync(AgentRunState target)
        {
            await using var scope = app.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<ITaskLifecycleStore>().TransitionAsync(
                task, tenant, principal, AgentRunState.Running, target);
        }
        var outcomes = await Task.WhenAll(TransitionAsync(AgentRunState.Completed), TransitionAsync(AgentRunState.Failed));
        var winner = Assert.Single(outcomes, outcome => outcome is not null);
        Assert.Single(outcomes, outcome => outcome is null);
        await using var verify = app.Services.CreateAsyncScope();
        var persisted = await verify.ServiceProvider.GetRequiredService<ITaskStore>().GetAsync(task);
        Assert.Equal(winner!.State, persisted?.State);
        Assert.Contains(winner.State, new[] { AgentRunState.Completed, AgentRunState.Failed });
    }

    [ApplicationMigrationPostgresFact]
    public async Task LostPostgresConnectionDuringStatusReadReturnsUnavailable()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN")!;
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var session = new SessionId(Ulid.NewUlid());
        var task = new TaskId(Ulid.NewUlid());
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection,
            db => db.MigrationsAssembly(typeof(ProductionHostRegistration).Assembly.FullName)).Options;
        await using (var setup = new OpenConnectDbContext(options))
            await setup.Database.MigrateAsync();
        await using (var seed = CreateHost(connection, tenant, principal))
        {
            await seed.StartAsync();
            await using var scope = seed.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ISessionStore>().UpsertAsync(new(session, tenant, principal, 1));
            await scope.ServiceProvider.GetRequiredService<ITaskStore>().AcceptAsync(
                new TaskAcceptance(task, tenant, principal, Guid.NewGuid().ToString("N")) { SessionId = session });
        }
        foreach (var (table, path) in new[] { ("Sessions", $"/openconnect/v1/sessions/{session.Value}"),
                                             ("Tasks", $"/openconnect/v1/tasks/{task.Value}") })
        {
            var killer = new TerminateReadConnection(connection, table);
            await using var app = CreateHost(connection, tenant, principal, interceptor: killer);
            await app.StartAsync();
            using var client = new HttpClient { BaseAddress = Address(app) };
            using var response = await client.GetAsync(path);
            Assert.True(killer.Terminated);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.DoesNotContain("postgres", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }
    }

    [ApplicationMigrationPostgresFact]
    public async Task LostPostgresConnectionDuringAdmissionReturnsUnavailableAndRollsBack()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN")!;
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection,
            db => db.MigrationsAssembly(typeof(ProductionHostRegistration).Assembly.FullName)).Options;
        await using (var setup = new OpenConnectDbContext(options))
            await setup.Database.MigrateAsync();
        var killer = new TerminateTaskConnection(connection);
        await using var app = CreateHost(connection, tenant, principal, new TestExecutor(), killer);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = Address(app) };
        var key = Guid.NewGuid().ToString("N");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/openconnect/v1/tasks")
        {
            Content = JsonContent.Create(new { clientTaskId = key, message = "test task" }),
        };
        request.Headers.Add("Idempotency-Key", key);
        using var response = await client.SendAsync(request);
        Assert.True(killer.Terminated);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        await using var sql = new NpgsqlConnection(connection);
        await sql.OpenAsync();
        await using var query = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM openconnect."Sessions" WHERE "TenantScope" = @tenant),
                   (SELECT count(*) FROM openconnect."Tasks" WHERE "TenantScope" = @tenant)
            """, sql);
        query.Parameters.AddWithValue("tenant", tenant.Value.ToString());
        await using var reader = await query.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(0, reader.GetInt64(0));
        Assert.Equal(0, reader.GetInt64(1));
    }

    [ApplicationMigrationPostgresFact]
    public async Task ShutdownDuringHttpAdmissionRollsBackPostgresSessionAndTask()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN")!;
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection,
            db => db.MigrationsAssembly(typeof(ProductionHostRegistration).Assembly.FullName)).Options;
        await using (var setup = new OpenConnectDbContext(options))
            await setup.Database.MigrateAsync();
        var blocker = new BlockTaskInsert();
        await using var app = CreateHost(connection, tenant, principal, new TestExecutor(), blocker);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = Address(app) };
        var key = Guid.NewGuid().ToString("N");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/openconnect/v1/tasks")
        {
            Content = JsonContent.Create(new { clientTaskId = key, message = "test task" }),
        };
        request.Headers.Add("Idempotency-Key", key);
        var pending = client.SendAsync(request);
        await blocker.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await using (var observer = new NpgsqlConnection(connection))
        {
            await observer.OpenAsync();
            await using var check = new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE state = 'active' AND query = 'SELECT pg_sleep(30)'", observer);
            var active = false;
            for (var attempt = 0; attempt < 50 && !active; attempt++)
            {
                active = (long)(await check.ExecuteScalarAsync())! > 0;
                if (!active)
                    await Task.Delay(100);
            }
            Assert.True(active, "The PostgreSQL test query did not become active.");
        }
        await app.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        try
        { using var stopped = await pending.WaitAsync(TimeSpan.FromSeconds(5)); Assert.Equal(HttpStatusCode.ServiceUnavailable, stopped.StatusCode); }
        catch (HttpRequestException) { }
        await using var sql = new NpgsqlConnection(connection);
        await sql.OpenAsync();
        await using var query = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM openconnect."Sessions" WHERE "TenantScope" = @tenant),
                   (SELECT count(*) FROM openconnect."Tasks" WHERE "TenantScope" = @tenant)
            """, sql);
        query.Parameters.AddWithValue("tenant", tenant.Value.ToString());
        await using var reader = await query.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(0, reader.GetInt64(0));
        Assert.Equal(0, reader.GetInt64(1));
    }

    [ApplicationMigrationPostgresFact]
    public async Task HttpTaskAdmissionPersistsScopedSessionBinding()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN")!;
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection,
            db => db.MigrationsAssembly(typeof(ProductionHostRegistration).Assembly.FullName)).Options;
        await using (var setup = new OpenConnectDbContext(options))
            await setup.Database.MigrateAsync();
        var executor = new TestExecutor();
        await using var app = CreateHost(connection, tenant, principal, executor);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = Address(app) };
        var key = Guid.NewGuid().ToString("N");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/openconnect/v1/tasks")
        {
            Content = JsonContent.Create(new { clientTaskId = key, message = "test task" }),
        };
        request.Headers.Add("Idempotency-Key", key);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var execution = await executor.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await using var scope = app.Services.CreateAsyncScope();
        Assert.NotNull(await scope.ServiceProvider.GetRequiredService<ISessionStore>().GetAsync(execution.SessionId, tenant, principal));
        await using var sql = new NpgsqlConnection(connection);
        await sql.OpenAsync();
        await using var query = new NpgsqlCommand("""
            SELECT count(*) FROM openconnect."Tasks" t JOIN openconnect."Sessions" s
              ON t."SessionId" = s."SessionId" AND t."TenantScope" = s."TenantScope" AND t."PrincipalScope" = s."PrincipalScope"
            WHERE t."ClientTaskId" = @key AND t."TenantScope" = @tenant AND t."PrincipalScope" = @principal
            """, sql);
        query.Parameters.AddWithValue("key", key);
        query.Parameters.AddWithValue("tenant", tenant.Value.ToString());
        query.Parameters.AddWithValue("principal", principal.Value.ToString());
        Assert.Equal(1L, await query.ExecuteScalarAsync());
        var location = response.Headers.Location!.ToString();
        await app.StopAsync();
        await using (var restarted = CreateHost(connection, tenant, principal, new TestExecutor()))
        {
            await restarted.StartAsync();
            using var restartedClient = new HttpClient { BaseAddress = Address(restarted) };
            using var status = await restartedClient.GetAsync(location);
            Assert.Equal(HttpStatusCode.OK, status.StatusCode);
            using var retry = new HttpRequestMessage(HttpMethod.Post, "/openconnect/v1/tasks")
            {
                Content = JsonContent.Create(new { clientTaskId = key, message = "test task" }),
            };
            retry.Headers.Add("Idempotency-Key", key);
            using var retryResponse = await restartedClient.SendAsync(retry);
            Assert.Equal(HttpStatusCode.Conflict, retryResponse.StatusCode);
        }
        foreach (var (otherTenant, otherPrincipal) in new[]
                 { (new TenantId(Ulid.NewUlid()), principal), (tenant, new PrincipalId(Ulid.NewUlid())) })
        {
            await using var foreign = CreateHost(connection, otherTenant, otherPrincipal);
            await foreign.StartAsync();
            using var foreignClient = new HttpClient { BaseAddress = Address(foreign) };
            using var status = await foreignClient.GetAsync(location);
            Assert.Equal(HttpStatusCode.NotFound, status.StatusCode);
        }
    }

    [ApplicationMigrationPostgresFact]
    public async Task HttpCreatedSessionPersistsThroughHostRestart()
    {
        var connection = Environment.GetEnvironmentVariable("OPENCONNECT_TEST_APPLICATION_POSTGRES_ADMIN")!;
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var options = new DbContextOptionsBuilder<OpenConnectDbContext>().UseNpgsql(connection,
            db => db.MigrationsAssembly(typeof(ProductionHostRegistration).Assembly.FullName)).Options;
        await using (var setup = new OpenConnectDbContext(options))
            await setup.Database.MigrateAsync();
        string location;
        DateTimeOffset createdAt;
        var eventTaskId = Ulid.NewUlid().ToString();
        await using (var first = CreateHost(connection, tenant, principal))
        {
            await first.StartAsync();
            using var client = new HttpClient { BaseAddress = Address(first) };
            using var response = await client.PostAsJsonAsync("/openconnect/v1/sessions", new { name = "test" });
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            location = response.Headers.Location!.ToString();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            createdAt = json.RootElement.GetProperty("createdAt").GetDateTimeOffset();
            var sessionId = new SessionId(Ulid.Parse(location.Split('/')[^1]));
            await using var scope = first.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ITaskStore>().AcceptAsync(
                new TaskAcceptance(new TaskId(Ulid.Parse(eventTaskId)), tenant, principal, Guid.NewGuid().ToString("N")) { SessionId = sessionId });
            var journal = scope.ServiceProvider.GetRequiredService<IEventJournal>();
            await journal.AppendAsync(new EventRecord(sessionId, 0, "message.delta", "screened") { TaskId = eventTaskId });
            var otherTenant = new TenantId(Ulid.NewUlid());
            var otherSession = new SessionId(Ulid.NewUlid());
            var otherTask = new TaskId(Ulid.NewUlid());
            await scope.ServiceProvider.GetRequiredService<ISessionStore>().UpsertAsync(new(otherSession, otherTenant, principal, 1));
            await scope.ServiceProvider.GetRequiredService<ITaskStore>().AcceptAsync(
                new TaskAcceptance(otherTask, otherTenant, principal, Guid.NewGuid().ToString("N")) { SessionId = otherSession });
            await Assert.ThrowsAsync<InvalidOperationException>(() => journal.AppendAsync(
                new EventRecord(sessionId, 0, "message.delta", "screened") { TaskId = otherTask.Value.ToString() }));
        }

        var id = new SessionId(Ulid.Parse(location.Split('/')[^1]));
        await using (var second = CreateHost(connection, tenant, principal))
        {
            await second.StartAsync();
            await using var scope = second.Services.CreateAsyncScope();
            var sessions = scope.ServiceProvider.GetRequiredService<ISessionStore>();
            Assert.Equal(id, (await sessions.GetAsync(id, tenant, principal))!.Id);
            Assert.Null(await sessions.GetAsync(id, new TenantId(Ulid.NewUlid()), principal));
            var journal = scope.ServiceProvider.GetRequiredService<IEventJournal>();
            var events = new List<EventRecord>();
            await foreach (var item in journal.ReplayAsync(id))
                events.Add(item);
            Assert.Equal(eventTaskId, Assert.Single(events).TaskId);
            using var client = new HttpClient { BaseAddress = Address(second) };
            using var response = await client.GetAsync(location);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.True((createdAt - json.RootElement.GetProperty("createdAt").GetDateTimeOffset()).Duration() < TimeSpan.FromMilliseconds(1));
        }
        foreach (var (otherTenant, otherPrincipal) in new[]
                 { (new TenantId(Ulid.NewUlid()), principal), (tenant, new PrincipalId(Ulid.NewUlid())) })
        {
            await using var foreign = CreateHost(connection, otherTenant, otherPrincipal);
            await foreign.StartAsync();
            using var client = new HttpClient { BaseAddress = Address(foreign) };
            using var response = await client.GetAsync(location);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
    }

    private static WebApplication CreateHost(string connection, TenantId tenant, PrincipalId principal, TestExecutor? executor = null, DbCommandInterceptor? interceptor = null, bool rejectAuthorization = false,
        IChatClient? chat = null, IDataProtectionProvider? protection = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<InMemorySessionStore>();
        builder.Services.AddSingleton<InMemoryTaskStore>();
        builder.Services.AddDbContext<OpenConnectDbContext>(options =>
        {
            options.UseNpgsql(connection, db => db.MigrationsAssembly(typeof(ProductionHostRegistration).Assembly.FullName));
            if (interceptor is not null)
                options.AddInterceptors(interceptor);
        });
        builder.Services.AddOpenConnectEntityFramework<OpenConnectDbContext>();
        if (executor is not null)
        {
            builder.Services.AddOpenConnectTaskExecution();
            builder.Services.AddSingleton<IHostTaskExecutor>(executor);
            builder.Services.AddSingleton<IHostTaskExecutionAuthorizer>(new TestAuthorizer(rejectAuthorization));
        }
        if (chat is not null)
        {
            builder.Services.AddOpenConnect(options => options.Privacy.Enabled = true);
            builder.Services.AddOpenConnectAgent("documentation-assistant");
            builder.Services.AddOpenConnectTaskExecution();
            builder.Services.AddSingleton<IHostTaskExecutionAuthorizer>(new TestAuthorizer(false));
            builder.Services.AddSingleton<IDataProtectionProvider>(protection ?? throw new ArgumentNullException(nameof(protection)));
            builder.Services.AddOpenConnectNativeAgentSessionProtection();
            builder.Services.AddSingleton<INativeSessionTurnGate, LocalNativeTurnGate>();
            builder.Services.AddScoped<ILiveUIHostExecutionInputsFactory, DocumentationExecutionInputsFactory>();
            builder.Services.AddSingleton<IDocumentationTaskChatProvider, DevelopmentTaskChatProvider>();
            builder.Services.AddSingleton(chat);
            builder.Services.AddOpenConnectLiveUIHostExecution();
        }
        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim("tenant_id", tenant.Value.ToString()),
                new Claim(ClaimTypes.NameIdentifier, principal.Value.ToString())], "test"));
            await next();
        });
        app.UseAuthorization();
        app.MapOpenConnect();
        return app;
    }

    private static Uri Address(WebApplication app) => new(app.Services.GetRequiredService<IServer>()
        .Features.Get<IServerAddressesFeature>()!.Addresses.Single());

    private sealed class TestExecutor : IHostTaskExecutor
    {
        public TaskCompletionSource<HostTaskExecution> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource? Release { get; init; }
        public async Task ExecuteAsync(HostTaskExecution task, CancellationToken cancellationToken)
        {
            Started.TrySetResult(task);
            if (Release is not null)
                await Release.Task.WaitAsync(cancellationToken);
        }
    }

    private sealed class TestAuthorizer(bool reject) : IHostTaskExecutionAuthorizer
    {
        public Task AuthorizeAsync(HostTaskExecution task, CancellationToken cancellationToken) =>
            reject ? Task.FromException(new UnauthorizedAccessException()) : Task.CompletedTask;
    }

    private sealed class BlockTaskInsert : DbCommandInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO openconnect.\"Tasks\"", StringComparison.Ordinal))
            {
                await using var stalled = command.Connection!.CreateCommand();
                stalled.Transaction = command.Transaction;
                stalled.CommandText = "SELECT pg_sleep(30)";
                Entered.TrySetResult();
                await stalled.ExecuteNonQueryAsync(cancellationToken);
            }
            return result;
        }
    }

    private sealed class BlockEventInsert : DbCommandInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO openconnect.\"Events\"", StringComparison.Ordinal))
            {
                Entered.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return result;
        }
    }

    private sealed class TerminateTaskConnection(string connection) : DbCommandInterceptor
    {
        public bool Terminated { get; private set; }
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!Terminated && command.CommandText.Contains("INSERT INTO openconnect.\"Tasks\"", StringComparison.Ordinal))
            {
                var backendPid = ((NpgsqlConnection)command.Connection!).ProcessID;
                await using var admin = new NpgsqlConnection(connection);
                await admin.OpenAsync(cancellationToken);
                await using var terminate = new NpgsqlCommand("SELECT pg_terminate_backend(@pid)", admin);
                terminate.Parameters.AddWithValue("pid", backendPid);
                Terminated = (bool)(await terminate.ExecuteScalarAsync(cancellationToken))!;
            }
            return result;
        }
    }

    private sealed class TerminateEventConnection(string connection) : DbCommandInterceptor
    {
        public bool Terminated { get; private set; }
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!Terminated && command.CommandText.Contains("INSERT INTO openconnect.\"Events\"", StringComparison.Ordinal))
            {
                var backendPid = ((NpgsqlConnection)command.Connection!).ProcessID;
                await using var admin = new NpgsqlConnection(connection);
                await admin.OpenAsync(cancellationToken);
                await using var terminate = new NpgsqlCommand("SELECT pg_terminate_backend(@pid)", admin);
                terminate.Parameters.AddWithValue("pid", backendPid);
                Terminated = (bool)(await terminate.ExecuteScalarAsync(cancellationToken))!;
            }
            return result;
        }
    }

    private sealed class TerminateReadConnection(string connection, string table) : DbCommandInterceptor
    {
        public bool Terminated { get; private set; }
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (!Terminated && command.CommandText.Contains($"FROM openconnect.\"{table}\"", StringComparison.Ordinal))
            {
                var backendPid = ((NpgsqlConnection)command.Connection!).ProcessID;
                await using var admin = new NpgsqlConnection(connection);
                await admin.OpenAsync(cancellationToken);
                await using var terminate = new NpgsqlCommand("SELECT pg_terminate_backend(@pid)", admin);
                terminate.Parameters.AddWithValue("pid", backendPid);
                Terminated = (bool)(await terminate.ExecuteScalarAsync(cancellationToken))!;
            }
            return result;
        }
    }
}
