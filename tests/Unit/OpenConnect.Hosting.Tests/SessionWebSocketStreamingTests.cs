using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.Client;
using OpenConnect.Hosting.AspNetCore;
using OpenConnect.Hosting.AspNetCore.Execution;
using OpenConnect.Hosting.AspNetCore.Streaming;
using Xunit;

namespace OpenConnect.Hosting.Tests;

public sealed class SessionWebSocketStreamingTests
{
    private const string FixtureScheme = "SessionWsFixture";
    private const string Tenant = "01ARZ3NDEKTSV4RRFFQ69G5FAV";
    private const string Principal = "01ARZ3NDEKTSV4RRFFQ69G5FAW";
    private const string OtherPrincipal = "01ARZ3NDEKTSV4RRFFQ69G5FAX";

    [Fact]
    public async Task Sdk_receives_registration_and_serialized_session_events()
    {
        await using var server = await HostFixture.StartAsync();
        var store = server.App.Services.GetRequiredService<InMemorySessionStore>();
        var session = store.Create(new TenantId(Ulid.Parse(Tenant)), new PrincipalId(Ulid.Parse(Principal)));
        await store.AppendEventAsync(session.Id.Value, "message.delta", "hello");
        var largeMessage = new string('x', 70_000);
        await store.AppendEventAsync(session.Id.Value, "message.delta", largeMessage);
        var taskId = new TaskId(Ulid.NewUlid());
        await store.AppendTaskEventAsync(session.Id.Value, taskId, "message.delta", "scoped");
        using var http = new HttpClient { BaseAddress = new Uri(server.BaseUri, "/openconnect/v1/") };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(FixtureScheme, $"{Tenant}:{Principal}");
        var sdk = new OpenConnectClient(http);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var events = sdk.SubscribeEventsWebSocketAsync(session.Id, 0, cancellation.Token).GetAsyncEnumerator();

        Assert.True(await events.MoveNextAsync());
        Assert.Equal("registered", events.Current.Type);
        using var registration = JsonDocument.Parse(events.Current.Data);
        Assert.Equal(session.Id.Value.ToString(), registration.RootElement.GetProperty("sessionId").GetString());
        using (var claim = store.TryClaimSoleConnection(session.Id))
            Assert.NotNull(claim);
        Assert.True(await events.MoveNextAsync());
        Assert.Equal("message.delta", events.Current.Type);
        Assert.Equal("hello", events.Current.Data);
        Assert.True(await events.MoveNextAsync());
        Assert.Equal(largeMessage, events.Current.Data);
        Assert.True(await events.MoveNextAsync());
        Assert.Equal(taskId.Value.ToString(), events.Current.TaskId);
        Assert.Equal("scoped", events.Current.Data);
    }

    [Fact]
    public async Task WebSocket_disconnect_releases_its_pending_interaction()
    {
        await using var server = await HostFixture.StartAsync();
        var store = server.App.Services.GetRequiredService<InMemorySessionStore>();
        var session = store.Create(new TenantId(Ulid.Parse(Tenant)), new PrincipalId(Ulid.Parse(Principal)));
        using var socket = await server.ConnectWebSocketAsync(session.Id.Value.ToString(), 0, Tenant, Principal);
        using var registration = await ReceiveJsonAsync(socket).WaitAsync(TimeSpan.FromSeconds(5));
        var connectionId = registration.RootElement.GetProperty("connectionId").GetString();
        var request = new ClientInteractionRequest(Guid.NewGuid().ToString("D"), "execute", "todo.completed", "SelectTab")
        { ConnectionId = connectionId };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var pending = store.RequestAsync(session.Id, request, "action", TimeSpan.FromSeconds(10), timeout.Token);
        using var issued = await ReceiveJsonAsync(socket).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ClientInteractionEventTypes.Request, issued.RootElement.GetProperty("type").GetString());

        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "test disconnect", timeout.Token);

        Assert.Null(await pending.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task WebSocket_streams_historical_and_live_events_with_cursor_resume()
    {
        await using var server = await HostFixture.StartAsync();
        var sessionStore = server.App.Services.GetRequiredService<InMemorySessionStore>();
        var tenantId = new TenantId(Ulid.Parse(Tenant));
        var principalId = new PrincipalId(Ulid.Parse(Principal));
        var session = sessionStore.Create(tenantId, principalId);

        // Pre-seed event 1 and 2
        await sessionStore.AppendEventAsync(session.Id.Value, "task.accepted", """{"taskId":"task-1"}""");
        await sessionStore.AppendEventAsync(session.Id.Value, "tool.started", """{"toolId":"search"}""");

        // Connect with afterSequence = 1 (should only receive event 2 and subsequent live events)
        using var client = await server.ConnectWebSocketAsync(session.Id.Value.ToString(), afterSequence: 1, Tenant, Principal);

        using (var registration = await ReceiveJsonAsync(client))
        {
            Assert.Equal("registered", registration.RootElement.GetProperty("type").GetString());
            Assert.Equal(session.Id.Value.ToString(), registration.RootElement.GetProperty("sessionId").GetString());
            Assert.False(string.IsNullOrWhiteSpace(registration.RootElement.GetProperty("connectionId").GetString()));
        }
        using (var presence = sessionStore.TryClaimSoleConnection(session.Id))
            Assert.NotNull(presence);

        // Read event 2
        var frame1 = await ReceiveJsonAsync(client);
        Assert.NotNull(frame1);
        Assert.Equal(2, frame1.RootElement.GetProperty("sequence").GetInt64());
        Assert.Equal("tool.started", frame1.RootElement.GetProperty("type").GetString());

        // Emit live event 3
        await sessionStore.AppendEventAsync(session.Id.Value, "tool.completed", """{"result":"ok"}""");

        // Read event 3
        var frame2 = await ReceiveJsonAsync(client);
        Assert.NotNull(frame2);
        Assert.Equal(3, frame2.RootElement.GetProperty("sequence").GetInt64());
        Assert.Equal("tool.completed", frame2.RootElement.GetProperty("type").GetString());

        // Graceful close
        await client.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        Assert.Equal(WebSocketState.Closed, client.State);
    }

    [Fact]
    public async Task WebSocket_supports_canonical_uuid_and_emits_canonical_agent_events()
    {
        await using var server = await HostFixture.StartAsync();
        var sessionStore = server.App.Services.GetRequiredService<InMemorySessionStore>();
        var tenantId = new TenantId(Ulid.Parse(Tenant));
        var principalId = new PrincipalId(Ulid.Parse(Principal));
        var session = sessionStore.Create(tenantId, principalId);

        var sessionUuid = Guid.Parse("987e6543-e21b-42d3-a456-426614174001");
        var resolver = server.App.Services.GetRequiredService<InMemorySessionUuidResolver>();
        resolver.Register(sessionUuid, session.Id.Value);

        var eventUuid = Guid.Parse("987e6543-e21b-42d3-a456-426614174010");
        var eventData = $$"""{"eventId":"{{eventUuid:D}}","occurredAt":"2026-03-01T12:00:00Z","step":1}""";
        await sessionStore.AppendEventAsync(session.Id.Value, "agent.step", eventData);

        using var client = await server.ConnectWebSocketAsync(sessionUuid.ToString("D"), afterSequence: 0, Tenant, Principal);

        using (var registration = await ReceiveJsonAsync(client))
            Assert.Equal("registered", registration.RootElement.GetProperty("type").GetString());

        var frame = await ReceiveJsonAsync(client);
        Assert.NotNull(frame);
        Assert.Equal("openconnect.v1", frame.RootElement.GetProperty("schemaVersion").GetString());
        Assert.Equal(eventUuid.ToString("D"), frame.RootElement.GetProperty("eventId").GetString());
        Assert.Equal(sessionUuid.ToString("D"), frame.RootElement.GetProperty("sessionId").GetString());
        Assert.Equal("agent.step", frame.RootElement.GetProperty("eventType").GetString());
        Assert.Equal(1, frame.RootElement.GetProperty("sequence").GetInt64());
        Assert.Equal("2026-03-01T12:00:00Z", frame.RootElement.GetProperty("occurredAt").GetString());

        await client.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
    }

    [Fact]
    public async Task WebSocket_rejects_unauthorized_origin_with_403()
    {
        await using var server = await HostFixture.StartAsync(options =>
        {
            options.AllowedOrigins = new List<string> { "https://trusted.example.test" };
        });
        var sessionStore = server.App.Services.GetRequiredService<InMemorySessionStore>();
        var session = sessionStore.Create(new TenantId(Ulid.Parse(Tenant)), new PrincipalId(Ulid.Parse(Principal)));

        // Untrusted origin
        var wsUri = server.GetWebSocketUri(session.Id.Value.ToString(), 0);
        using var client = new ClientWebSocket();
        client.Options.AddSubProtocol("openconnect.v1");
        client.Options.SetRequestHeader("Origin", "https://malicious.attacker.test");
        client.Options.SetRequestHeader("Authorization", $"{FixtureScheme} {Tenant}:{Principal}");

        var ex = await Assert.ThrowsAsync<WebSocketException>(() => client.ConnectAsync(wsUri, CancellationToken.None));
        // HTTP 403 will cause handshake failure
    }

    [Fact]
    public async Task Public_SessionWebSocketOptions_configures_AllowedOrigins_and_AllowMissingOrigin()
    {
        Assert.True(typeof(SessionWebSocketOptions).IsPublic);

        // AllowMissingOrigin defaults to true: missing Origin is permitted even when AllowedOrigins is non-empty.
        await using (var allowMissingServer = await HostFixture.StartAsync(configureServices: services =>
        {
            services.Configure<SessionWebSocketOptions>(o =>
            {
                o.AllowedOrigins = ["https://trusted.example.test"];
                o.KeepAliveInterval = TimeSpan.FromSeconds(15);
            });
        }))
        {
            var store = allowMissingServer.App.Services.GetRequiredService<InMemorySessionStore>();
            var session = store.Create(new TenantId(Ulid.Parse(Tenant)), new PrincipalId(Ulid.Parse(Principal)));

            // Allowed origin succeeds
            using var trusted = new ClientWebSocket();
            trusted.Options.AddSubProtocol("openconnect.v1");
            trusted.Options.SetRequestHeader("Origin", "https://trusted.example.test");
            trusted.Options.SetRequestHeader("Authorization", $"{FixtureScheme} {Tenant}:{Principal}");
            await trusted.ConnectAsync(allowMissingServer.GetWebSocketUri(session.Id.Value.ToString(), 0), CancellationToken.None);
            using (var reg = await ReceiveJsonAsync(trusted).WaitAsync(TimeSpan.FromSeconds(5)))
                Assert.Equal("registered", reg.RootElement.GetProperty("type").GetString());
            await trusted.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);

            // Missing origin also succeeds by default (AllowMissingOrigin == true)
            using var noOrigin = await allowMissingServer.ConnectWebSocketAsync(session.Id.Value.ToString(), 0, Tenant, Principal);
            using (var reg = await ReceiveJsonAsync(noOrigin).WaitAsync(TimeSpan.FromSeconds(5)))
                Assert.Equal("registered", reg.RootElement.GetProperty("type").GetString());
            await noOrigin.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        }

        // AllowMissingOrigin = false rejects requests without Origin header with HTTP 403.
        await using (var strictOriginServer = await HostFixture.StartAsync(configureServices: services =>
        {
            services.Configure<SessionWebSocketOptions>(o =>
            {
                o.AllowedOrigins = ["https://trusted.example.test"];
                o.AllowMissingOrigin = false;
            });
        }))
        {
            var store = strictOriginServer.App.Services.GetRequiredService<InMemorySessionStore>();
            var session = store.Create(new TenantId(Ulid.Parse(Tenant)), new PrincipalId(Ulid.Parse(Principal)));

            using var noOrigin = new ClientWebSocket();
            noOrigin.Options.AddSubProtocol("openconnect.v1");
            noOrigin.Options.SetRequestHeader("Authorization", $"{FixtureScheme} {Tenant}:{Principal}");
            await Assert.ThrowsAsync<WebSocketException>(() =>
                noOrigin.ConnectAsync(strictOriginServer.GetWebSocketUri(session.Id.Value.ToString(), 0), CancellationToken.None));
        }
    }

    [Fact]
    public async Task WebSocket_closes_with_MessageTooBig_when_incoming_message_exceeds_MaxIncomingMessageSize()
    {
        await using var server = await HostFixture.StartAsync(configureServices: services =>
        {
            services.Configure<SessionWebSocketOptions>(o => o.MaxIncomingMessageSize = 64);
        });
        var store = server.App.Services.GetRequiredService<InMemorySessionStore>();
        var session = store.Create(new TenantId(Ulid.Parse(Tenant)), new PrincipalId(Ulid.Parse(Principal)));

        using var socket = await server.ConnectWebSocketAsync(session.Id.Value.ToString(), 0, Tenant, Principal);
        using (var reg = await ReceiveJsonAsync(socket).WaitAsync(TimeSpan.FromSeconds(5)))
            Assert.Equal("registered", reg.RootElement.GetProperty("type").GetString());

        var oversized = Encoding.UTF8.GetBytes(new string('a', 128));
        await socket.SendAsync(oversized, WebSocketMessageType.Text, endOfMessage: true, CancellationToken.None);

        var (_, status, _) = await DrainAsync(socket);
        Assert.Equal(WebSocketCloseStatus.MessageTooBig, status);
    }

    [Fact]
    public async Task Canonical_uuid_WebSocket_emits_explicit_error_frame_for_non_projectable_records_and_matches_http_422()
    {
        await using var server = await HostFixture.StartAsync();
        var store = server.App.Services.GetRequiredService<InMemorySessionStore>();
        var session = store.Create(new TenantId(Ulid.Parse(Tenant)), new PrincipalId(Ulid.Parse(Principal)));

        var sessionUuid = Guid.Parse("123e4567-e89b-12d3-a456-426614174190");
        server.App.Services.GetRequiredService<InMemorySessionUuidResolver>().Register(sessionUuid, session.Id.Value);

        // Seq 1: legacy non-projectable record (no eventId / occurredAt)
        await store.AppendEventAsync(session.Id.Value, "legacy.note", """{"text":"no-identity"}""");
        // Seq 2: valid canonical record
        var event2Uuid = Guid.Parse("123e4567-e89b-12d3-a456-426614174192");
        await store.AppendEventAsync(session.Id.Value, "agent.step", $$"""{"eventId":"{{event2Uuid:D}}","occurredAt":"2026-03-01T12:00:00Z","step":2}""");

        // HTTP parity check: GET /openconnect/v1/sessions/{uuid}/events returns 422 with the same problem type
        using (var http = new HttpClient { BaseAddress = server.BaseUri })
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(FixtureScheme, $"{Tenant}:{Principal}");
            var httpResp = await http.GetAsync($"/openconnect/v1/sessions/{sessionUuid:D}/events?afterSequence=0");
            Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, httpResp.StatusCode);
            var httpBody = await httpResp.Content.ReadAsStringAsync();
            Assert.Contains("https://openconnect.dev/problems/legacy-event-without-canonical-identity", httpBody, StringComparison.Ordinal);
        }

        // Initial replay + live delivery on canonical UUID WebSocket
        using (var ws = await server.ConnectWebSocketAsync(sessionUuid.ToString("D"), afterSequence: 0, Tenant, Principal))
        {
            using (var reg = await ReceiveJsonAsync(ws).WaitAsync(TimeSpan.FromSeconds(5)))
                Assert.Equal("registered", reg.RootElement.GetProperty("type").GetString());

            // Seq 1: explicit error control frame (never silently skipped, never fabricates eventId/occurredAt)
            using (var err1 = await ReceiveJsonAsync(ws).WaitAsync(TimeSpan.FromSeconds(5)))
            {
                Assert.Equal("error", err1.RootElement.GetProperty("type").GetString());
                Assert.Equal("https://openconnect.dev/problems/legacy-event-without-canonical-identity", err1.RootElement.GetProperty("problemType").GetString());
                Assert.Equal(422, err1.RootElement.GetProperty("status").GetInt32());
                Assert.Equal(1, err1.RootElement.GetProperty("sequence").GetInt64());
                Assert.False(err1.RootElement.TryGetProperty("eventId", out _));
                Assert.False(err1.RootElement.TryGetProperty("occurredAt", out _));
            }

            // Seq 2: canonical event follows cleanly
            using (var ev2 = await ReceiveJsonAsync(ws).WaitAsync(TimeSpan.FromSeconds(5)))
            {
                Assert.Equal(event2Uuid.ToString("D"), ev2.RootElement.GetProperty("eventId").GetString());
                Assert.Equal(2, ev2.RootElement.GetProperty("sequence").GetInt64());
            }

            // Live delivery of Seq 3: another non-projectable legacy record
            await store.AppendEventAsync(session.Id.Value, "legacy.live", """{"text":"live-no-identity"}""");
            using (var err3 = await ReceiveJsonAsync(ws).WaitAsync(TimeSpan.FromSeconds(5)))
            {
                Assert.Equal("error", err3.RootElement.GetProperty("type").GetString());
                Assert.Equal("https://openconnect.dev/problems/legacy-event-without-canonical-identity", err3.RootElement.GetProperty("problemType").GetString());
                Assert.Equal(422, err3.RootElement.GetProperty("status").GetInt32());
                Assert.Equal(3, err3.RootElement.GetProperty("sequence").GetInt64());
            }

            await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        }

        // Deterministic reconnect: afterSequence=1 skips withheld seq 1 and resumes at canonical seq 2
        using (var wsResume = await server.ConnectWebSocketAsync(sessionUuid.ToString("D"), afterSequence: 1, Tenant, Principal))
        {
            using (var reg = await ReceiveJsonAsync(wsResume).WaitAsync(TimeSpan.FromSeconds(5)))
                Assert.Equal("registered", reg.RootElement.GetProperty("type").GetString());

            using (var resumed = await ReceiveJsonAsync(wsResume).WaitAsync(TimeSpan.FromSeconds(5)))
            {
                Assert.Equal(event2Uuid.ToString("D"), resumed.RootElement.GetProperty("eventId").GetString());
                Assert.Equal(2, resumed.RootElement.GetProperty("sequence").GetInt64());
            }

            await wsResume.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        }
    }

    [Fact]
    public async Task WebSocket_conceals_foreign_tenant_session_with_404()
    {
        await using var server = await HostFixture.StartAsync();
        var sessionStore = server.App.Services.GetRequiredService<InMemorySessionStore>();
        var session = sessionStore.Create(new TenantId(Ulid.Parse(Tenant)), new PrincipalId(Ulid.Parse(Principal)));

        // Connect with other principal/tenant
        var wsUri = server.GetWebSocketUri(session.Id.Value.ToString(), 0);
        using var client = new ClientWebSocket();
        client.Options.AddSubProtocol("openconnect.v1");
        client.Options.SetRequestHeader("Authorization", $"{FixtureScheme} {Tenant}:{OtherPrincipal}");

        var ex = await Assert.ThrowsAsync<WebSocketException>(() => client.ConnectAsync(wsUri, CancellationToken.None));
    }

    [Fact]
    public async Task WebSocket_closes_when_authentication_expires_and_delivers_no_later_events()
    {
        await using var server = await HostFixture.StartAsync(configureServices: FastRecheck);
        var store = server.App.Services.GetRequiredService<InMemorySessionStore>();
        var session = store.Create(new TenantId(Ulid.Parse(Tenant)), new PrincipalId(Ulid.Parse(Principal)));
        using var socket = await server.ConnectWebSocketAsync(session.Id.Value.ToString(), 0, Tenant, Principal, TimeSpan.FromSeconds(2));
        using (var registration = await ReceiveJsonAsync(socket).WaitAsync(TimeSpan.FromSeconds(5)))
            Assert.Equal("registered", registration.RootElement.GetProperty("type").GetString());
        await store.AppendEventAsync(session.Id.Value, "message.delta", "before");
        using (var before = await ReceiveJsonAsync(socket).WaitAsync(TimeSpan.FromSeconds(5)))
            Assert.Equal("message.delta", before.RootElement.GetProperty("type").GetString());

        await Task.Delay(TimeSpan.FromSeconds(2.3));
        await store.AppendEventAsync(session.Id.Value, "message.delta", "after-expiry");

        var (frames, status, description) = await DrainAsync(socket);
        Assert.Equal(0, frames);
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, status);
        Assert.Equal("authentication expired", description);
    }

    [Fact]
    public async Task WebSocket_closes_when_host_validator_revokes_authorization()
    {
        var validator = new ToggleValidator();
        await using var server = await HostFixture.StartAsync(
            configureServices: services =>
            {
                FastRecheck(services);
                services.AddSingleton<ISessionStreamAuthorizationValidator>(validator);
            });
        var store = server.App.Services.GetRequiredService<InMemorySessionStore>();
        var session = store.Create(new TenantId(Ulid.Parse(Tenant)), new PrincipalId(Ulid.Parse(Principal)));
        using var socket = await server.ConnectWebSocketAsync(session.Id.Value.ToString(), 0, Tenant, Principal);
        using (await ReceiveJsonAsync(socket).WaitAsync(TimeSpan.FromSeconds(5)))
            Assert.True(socket.State == WebSocketState.Open);
        await store.AppendEventAsync(session.Id.Value, "message.delta", "allowed");
        using (var allowed = await ReceiveJsonAsync(socket).WaitAsync(TimeSpan.FromSeconds(5)))
            Assert.Equal("message.delta", allowed.RootElement.GetProperty("type").GetString());

        validator.Allowed = false;
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        await store.AppendEventAsync(session.Id.Value, "message.delta", "after-revoke");

        var (frames, status, description) = await DrainAsync(socket);
        Assert.Equal(0, frames);
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, status);
        Assert.Equal("authorization revoked", description);
    }

    [Fact]
    public async Task WebSocket_closes_when_session_is_removed()
    {
        await using var server = await HostFixture.StartAsync(configureServices: FastRecheck);
        var store = server.App.Services.GetRequiredService<InMemorySessionStore>();
        var session = store.Create(new TenantId(Ulid.Parse(Tenant)), new PrincipalId(Ulid.Parse(Principal)));
        using var socket = await server.ConnectWebSocketAsync(session.Id.Value.ToString(), 0, Tenant, Principal);
        using (await ReceiveJsonAsync(socket).WaitAsync(TimeSpan.FromSeconds(5)))
            Assert.True(socket.State == WebSocketState.Open);

        Assert.True(store.Remove(session.Id.Value));

        var (_, status, description) = await DrainAsync(socket);
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, status);
        Assert.Equal("authorization revoked", description);
    }

    [Fact]
    public async Task WebSocket_fails_closed_when_host_validator_throws()
    {
        await using var server = await HostFixture.StartAsync(
            configureServices: services =>
            {
                FastRecheck(services);
                services.AddSingleton<ISessionStreamAuthorizationValidator>(new ToggleValidator { Throw = true });
            });
        var store = server.App.Services.GetRequiredService<InMemorySessionStore>();
        var session = store.Create(new TenantId(Ulid.Parse(Tenant)), new PrincipalId(Ulid.Parse(Principal)));
        using var socket = await server.ConnectWebSocketAsync(session.Id.Value.ToString(), 0, Tenant, Principal);

        var (_, status, description) = await DrainAsync(socket);
        Assert.Equal(WebSocketCloseStatus.InternalServerError, status);
        Assert.Equal("authorization check failed", description);
    }

    [Fact]
    public async Task WebSocket_without_expiry_or_validator_keeps_streaming_across_rechecks()
    {
        await using var server = await HostFixture.StartAsync(configureServices: FastRecheck);
        var store = server.App.Services.GetRequiredService<InMemorySessionStore>();
        var session = store.Create(new TenantId(Ulid.Parse(Tenant)), new PrincipalId(Ulid.Parse(Principal)));
        using var socket = await server.ConnectWebSocketAsync(session.Id.Value.ToString(), 0, Tenant, Principal);
        using (await ReceiveJsonAsync(socket).WaitAsync(TimeSpan.FromSeconds(5)))
            Assert.True(socket.State == WebSocketState.Open);

        await Task.Delay(TimeSpan.FromMilliseconds(600));
        await store.AppendEventAsync(session.Id.Value, "message.delta", "still-open");

        using var frame = await ReceiveJsonAsync(socket).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("message.delta", frame.RootElement.GetProperty("type").GetString());
        Assert.Equal(WebSocketState.Open, socket.State);
    }

    private static void FastRecheck(IServiceCollection services)
        => services.Configure<SessionStreamAuthorizationOptions>(o => o.RecheckInterval = TimeSpan.FromMilliseconds(100));

    [Fact]
    public async Task WebSocket_fails_closed_when_host_validator_exceeds_timeout()
    {
        var validator = new HangingValidator();
        await using var server = await HostFixture.StartAsync(configureServices: services =>
        {
            services.Configure<SessionStreamAuthorizationOptions>(o =>
            {
                o.RecheckInterval = TimeSpan.FromMilliseconds(100);
                o.ValidatorTimeout = TimeSpan.FromMilliseconds(300);
            });
            services.AddSingleton<ISessionStreamAuthorizationValidator>(validator);
        });
        var store = server.App.Services.GetRequiredService<InMemorySessionStore>();
        var session = store.Create(new TenantId(Ulid.Parse(Tenant)), new PrincipalId(Ulid.Parse(Principal)));
        using var socket = await server.ConnectWebSocketAsync(session.Id.Value.ToString(), 0, Tenant, Principal);

        var (_, status, description) = await DrainAsync(socket);
        Assert.Equal(WebSocketCloseStatus.InternalServerError, status);
        Assert.Equal("authorization check failed", description);
        Assert.True(validator.Calls >= 1);
    }

    [Fact]
    public async Task WebSocket_enforces_expiry_from_exp_claim_when_scheme_supplies_no_expires_utc()
    {
        await using var server = await HostFixture.StartAsync(configureServices: FastRecheck);
        var store = server.App.Services.GetRequiredService<InMemorySessionStore>();
        var session = store.Create(new TenantId(Ulid.Parse(Tenant)), new PrincipalId(Ulid.Parse(Principal)));
        var exp = DateTimeOffset.UtcNow.AddSeconds(2).ToUnixTimeSeconds();
        var wsUri = server.GetWebSocketUri(session.Id.Value.ToString(), 0);
        using var socket = new ClientWebSocket();
        socket.Options.AddSubProtocol("openconnect.v1");
        socket.Options.SetRequestHeader("Authorization", $"{FixtureScheme} {Tenant}:{Principal}");
        socket.Options.SetRequestHeader("X-Test-Exp", exp.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await socket.ConnectAsync(wsUri, CancellationToken.None);

        var (_, status, description) = await DrainAsync(socket);
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, status);
        Assert.Equal("authentication expired", description);
    }

    [Fact]
    public async Task WebSocket_raises_recheck_interval_below_floor_to_100_ms()
    {
        var validator = new ToggleValidator();
        await using var server = await HostFixture.StartAsync(configureServices: services =>
        {
            services.Configure<SessionStreamAuthorizationOptions>(o => o.RecheckInterval = TimeSpan.Zero);
            services.AddSingleton<ISessionStreamAuthorizationValidator>(validator);
        });
        var store = server.App.Services.GetRequiredService<InMemorySessionStore>();
        var session = store.Create(new TenantId(Ulid.Parse(Tenant)), new PrincipalId(Ulid.Parse(Principal)));
        using var socket = await server.ConnectWebSocketAsync(session.Id.Value.ToString(), 0, Tenant, Principal);
        using (await ReceiveJsonAsync(socket).WaitAsync(TimeSpan.FromSeconds(5)))
            Assert.True(socket.State == WebSocketState.Open);

        await Task.Delay(TimeSpan.FromSeconds(1));

        // At the 100 ms floor a one second window allows at most about 10 checks plus the initial one.
        Assert.InRange(validator.Calls, 1, 15);
        Assert.Equal(WebSocketState.Open, socket.State);
    }

    private sealed class HangingValidator : ISessionStreamAuthorizationValidator
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public ValueTask<bool> IsAuthorizedAsync(ClaimsPrincipal principal, SessionId sessionId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            // Deliberately ignores cancellation to prove the handler bounds the call itself.
            return new ValueTask<bool>(new TaskCompletionSource<bool>().Task);
        }
    }

    private sealed class ToggleValidator : ISessionStreamAuthorizationValidator
    {
        public volatile bool Allowed = true;
        public volatile bool Throw;
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);

        public ValueTask<bool> IsAuthorizedAsync(ClaimsPrincipal principal, SessionId sessionId, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Throw ? throw new InvalidOperationException("secret-token-value") : ValueTask.FromResult(Allowed);
        }
    }

    private static async Task<(int Frames, WebSocketCloseStatus? Status, string? Description)> DrainAsync(ClientWebSocket socket)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[2048];
        var frames = 0;
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, timeout.Token);
            if (result.MessageType == WebSocketMessageType.Close)
                return (frames, result.CloseStatus, result.CloseStatusDescription);
            if (result.EndOfMessage)
                frames++;
        }
    }

    private static async Task<JsonDocument> ReceiveJsonAsync(ClientWebSocket client)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[2048];
        WebSocketReceiveResult result;
        do
        {
            result = await client.ReceiveAsync(buffer, CancellationToken.None);
            ms.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);

        var utf8 = ms.ToArray();
        return JsonDocument.Parse(utf8);
    }

    private sealed class HostFixture : IAsyncDisposable
    {
        public WebApplication App { get; }
        public Uri BaseUri { get; }

        private HostFixture(WebApplication app, Uri baseUri)
        {
            App = app;
            BaseUri = baseUri;
        }

        public static async Task<HostFixture> StartAsync(
            Action<SessionWebSocketOptions>? configureOptions = null,
            Action<IServiceCollection>? configureServices = null)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.ConfigureKestrel(opt => opt.Listen(System.Net.IPAddress.Loopback, 0));
            builder.Services.AddAuthentication(FixtureScheme).AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(FixtureScheme, _ => { });
            builder.Services.AddAuthorization();
            builder.Services.AddSingleton<InMemorySessionStore>();
            builder.Services.AddSingleton<InMemoryTaskStore>();
            builder.Services.AddSingleton<InMemorySessionUuidResolver>();
            builder.Services.AddSingleton<ISessionUuidResolver>(sp => sp.GetRequiredService<InMemorySessionUuidResolver>());

            if (configureOptions is not null)
            {
                builder.Services.Configure(configureOptions);
            }

            configureServices?.Invoke(builder.Services);

            var app = builder.Build();
            app.UseWebSockets();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapOpenConnect();

            await app.StartAsync();
            var address = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
                .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!
                .Addresses.Single();

            return new HostFixture(app, new Uri(address));
        }

        public Uri GetWebSocketUri(string sessionId, long afterSequence)
        {
            var wsBase = BaseUri.ToString().Replace("http://", "ws://", StringComparison.Ordinal).TrimEnd('/');
            return new Uri($"{wsBase}/openconnect/v1/sessions/{sessionId}/events?afterSequence={afterSequence}");
        }

        public async Task<ClientWebSocket> ConnectWebSocketAsync(string sessionId, long afterSequence, string tenant, string principal, TimeSpan? lifetime = null)
        {
            var wsUri = GetWebSocketUri(sessionId, afterSequence);
            var client = new ClientWebSocket();
            client.Options.AddSubProtocol("openconnect.v1");
            client.Options.SetRequestHeader("Authorization", $"{FixtureScheme} {tenant}:{principal}" + (lifetime is { } l ? $":{DateTimeOffset.UtcNow.Add(l).ToUnixTimeMilliseconds()}" : string.Empty));
            await client.ConnectAsync(wsUri, CancellationToken.None);
            return client;
        }

        public async ValueTask DisposeAsync()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            { await App.StopAsync(cts.Token); }
            finally { await App.DisposeAsync(); }
        }
    }

    private sealed class TestAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public TestAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            Microsoft.Extensions.Logging.ILoggerFactory logger,
            System.Text.Encodings.Web.UrlEncoder encoder)
            : base(options, logger, encoder) { }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var auth = Request.Headers.Authorization.ToString();
            if (string.IsNullOrWhiteSpace(auth) || !auth.StartsWith(FixtureScheme + " ", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(AuthenticateResult.NoResult());

            var token = auth[(FixtureScheme.Length + 1)..].Trim();
            var parts = token.Split(':');
            if (parts.Length is not (2 or 3))
                return Task.FromResult(AuthenticateResult.Fail("Malformed token."));

            var claims = new[]
            {
                new Claim("tenant_id", parts[0]),
                new Claim(ClaimTypes.NameIdentifier, parts[1]),
                new Claim("sub", parts[1])
            };
            if (Request.Headers.TryGetValue("X-Test-Exp", out var expHeader))
                claims = [.. claims, new Claim("exp", expHeader.ToString())];
            var identity = new ClaimsIdentity(claims, FixtureScheme);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(
                new ClaimsPrincipal(identity),
                new AuthenticationProperties
                {
                    ExpiresUtc = parts.Length == 3 ? DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture)) : null
                },
                FixtureScheme)));
        }
    }
}
