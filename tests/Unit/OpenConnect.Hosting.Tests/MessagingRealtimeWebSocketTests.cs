using System.Net.WebSockets;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Hosting.AspNetCore.Messaging;
using Xunit;

namespace OpenConnect.Hosting.AspNetCore.Tests;

public sealed class MessagingRealtimeWebSocketTests
{
    [Fact]
    public async Task VerifiedTicketBindsItsIdentityToTheWebSocketRequest()
    {
        var services = new ServiceCollection();
        services.AddOpenConnectMessagingHosting(options =>
        {
            options.Enabled = true;
            options.UseAuthenticatedApplicationId = true;
            options.RequireRealtimeCredentialValidation = true;
        });
        services.AddSingleton<IMessagingRealtimeCredentialValidator>(new MutableRealtimeValidator());
        using var provider = services.BuildServiceProvider();
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var expiry = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds());
        var identity = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tenant_id", tenant.Value.ToString()), new Claim(ClaimTypes.NameIdentifier, principal.Value.ToString()),
            new Claim("application_id", "app"), new Claim("exp", expiry.ToUnixTimeSeconds().ToString())], "test"));
        var tickets = (IMessagingAuthenticatedWebSocketTicketService)provider.GetRequiredService<IMessagingWebSocketTicketService>();
        var ticket = await tickets.IssueAuthenticatedAsync(tenant, "app", principal, null, null, expiry, identity);
        var context = new DefaultHttpContext { RequestServices = provider };
        var feature = new InspectIdentityFeature(context, principal);
        context.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpWebSocketFeature>(feature);
        context.Request.QueryString = new QueryString("?ticket=" + ticket.Ticket);
        await Assert.ThrowsAsync<InvalidOperationException>(() => MessagingRealtimeWebSocketHandler.HandleAsync(context, CancellationToken.None));
        Assert.True(feature.Reached);
    }

    [Fact]
    public async Task DeliveryOutageClosesConnectionsAndBlocksNewSocketsUntilRecovery()
    {
        var options = new MessagingHostingOptions();
        var hub = new MessagingRealtimeHub(Options.Create(options));
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        using var connection = hub.RegisterConnection(tenant, principal, null, default);
        hub.SetDeliveryAvailable(false);
        Assert.True(connection.Token.IsCancellationRequested);
        Assert.Equal("delivery_unavailable_replay_required", connection.CloseReason);
        Assert.Null(hub.TryRegisterConnection(tenant, principal, null, default));
        var socket = new RecordingWebSocket();
        await MessagingRealtimeWebSocketHandler.PumpConnectionAsync(socket, hub, tenant, principal, null, options,
            TimeProvider.System, CancellationToken.None);
        Assert.Equal("delivery_unavailable_replay_required", socket.CloseStatusDescription);
        hub.SetDeliveryAvailable(true);
        using var recovered = hub.TryRegisterConnection(tenant, principal, null, default);
        Assert.NotNull(recovered);
        Assert.False(recovered.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task DeliveryOutageFencesConcurrentRegistrations()
    {
        var hub = new MessagingRealtimeHub(Options.Create(new MessagingHostingOptions()));
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        using var start = new ManualResetEventSlim(false);
        var registrations = Enumerable.Range(0, 32).Select(_ => Task.Run(() =>
        {
            start.Wait();
            return hub.TryRegisterConnection(tenant, principal, null, default);
        })).ToArray();
        start.Set();
        hub.SetDeliveryAvailable(false);
        foreach (var connection in await Task.WhenAll(registrations))
        {
            if (connection is null)
                continue;
            Assert.True(connection.Token.IsCancellationRequested);
            hub.UnregisterConnection(connection.ConnectionId);
        }
        Assert.Null(hub.TryRegisterConnection(tenant, principal, null, default));
    }

    [Fact]
    public async Task AuthenticatedTicketRetainsSnapshotWithoutSerializingIdentity()
    {
        var service = new InMemoryMessagingWebSocketTicketService(Options.Create(new MessagingHostingOptions()));
        var identity = new ClaimsIdentity([new Claim("token_id", "original")], "test");
        var issued = await service.IssueAuthenticatedAsync(new TenantId(Ulid.NewUlid()), "app", new PrincipalId(Ulid.NewUlid()),
            null, null, DateTimeOffset.UtcNow.AddMinutes(1), new ClaimsPrincipal(identity));
        identity.AddClaim(new Claim("token_id", "later"));
        var consumed = await service.TryConsumeAsync(issued.Ticket, null);
        Assert.NotNull(consumed?.AuthorizationPrincipal);
        Assert.Single(consumed.AuthorizationPrincipal.FindAll("token_id"));
        Assert.DoesNotContain("original", JsonSerializer.Serialize(consumed));
    }

    [Fact]
    public async Task RealtimeRequiringValidationRejectsTicketWithoutBoundIdentity()
    {
        var services = new ServiceCollection();
        services.AddOpenConnectMessagingHosting(options => { options.Enabled = true; options.RequireRealtimeCredentialValidation = true; });
        services.AddSingleton<IMessagingRealtimeCredentialValidator>(new MutableRealtimeValidator());
        using var provider = services.BuildServiceProvider();
        var tickets = provider.GetRequiredService<IMessagingWebSocketTicketService>();
        var ticket = await tickets.IssueAsync(new TenantId(Ulid.NewUlid()), "openconnect", new PrincipalId(Ulid.NewUlid()), null, null);
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpWebSocketFeature>(new FakeWebSocketFeature());
        context.Request.QueryString = new QueryString("?ticket=" + ticket.Ticket);
        await MessagingRealtimeWebSocketHandler.HandleAsync(context, CancellationToken.None);
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    [Fact]
    public async Task ApplicationScopedRealtimeRejectsEventsWithoutDeviceAuthorization()
    {
        var options = new MessagingHostingOptions
        {
            ApplicationId = "app",
            UseAuthenticatedApplicationId = true,
            RequireRealtimeCredentialValidation = true
        };
        using var provider = new ServiceCollection().AddSingleton<IMessagingRealtimeCredentialValidator>(new MutableRealtimeValidator()).BuildServiceProvider();
        var hub = new MessagingRealtimeHub(Options.Create(options));
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var socket = new RecordingWebSocket();
        var claims = new ClaimsPrincipal(new ClaimsIdentity([new Claim("token_id", "test")], "test"));
        var pump = MessagingRealtimeWebSocketHandler.PumpConnectionAsync(socket, hub, tenant, principal, null, options,
            TimeProvider.System, CancellationToken.None, provider.GetRequiredService<IServiceScopeFactory>(), DateTimeOffset.UtcNow.AddMinutes(1), claims);
        var envelope = new MessagingEventEnvelope(1, "event", MessagingEventTypes.MessageCommitted, tenant,
            new ConversationId(Ulid.NewUlid()), 1, "", DateTimeOffset.UtcNow, "{}");
        await hub.PublishToApplicationPrincipalAsync(tenant, "app", principal, envelope);
        await pump.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, socket.SendCount);
        Assert.Equal("authorization_unavailable", socket.CloseStatusDescription);
    }

    [Fact]
    public async Task RealtimeAuthorizationStopsDeliveryWhenGrantIsRevoked()
    {
        var options = new MessagingHostingOptions { RequireRealtimeCredentialValidation = true, WebSocketDeviceValidationInterval = TimeSpan.FromSeconds(5) };
        var validator = new MutableRealtimeValidator();
        using var provider = new ServiceCollection().AddSingleton<IMessagingRealtimeCredentialValidator>(validator).BuildServiceProvider();
        var hub = new MessagingRealtimeHub(Options.Create(options));
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var socket = new RecordingWebSocket();
        var claims = new ClaimsPrincipal(new ClaimsIdentity([new Claim("token_id", "test")], "test"));
        var pump = MessagingRealtimeWebSocketHandler.PumpConnectionAsync(socket, hub, tenant, principal, null, options,
            TimeProvider.System, CancellationToken.None, provider.GetRequiredService<IServiceScopeFactory>(), DateTimeOffset.UtcNow.AddMinutes(1), claims);
        var envelope = new MessagingEventEnvelope(1, "first", MessagingEventTypes.MessageCommitted, tenant, null, 1, "cursor", DateTimeOffset.UtcNow, "{}");
        await hub.PublishToPrincipalAsync(tenant, principal, envelope);
        await socket.FirstSend.Task.WaitAsync(TimeSpan.FromSeconds(5));
        validator.Allowed = false;
        await hub.PublishToPrincipalAsync(tenant, principal, envelope with { EventId = "second" });
        await pump.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, socket.SendCount);
        Assert.Equal("authorization_unavailable", socket.CloseStatusDescription);
    }

    private sealed class MutableRealtimeValidator : IMessagingRealtimeCredentialValidator
    {
        public bool Allowed { get; set; } = true;
        public ValueTask<bool> IsAuthorizedAsync(ClaimsPrincipal principal, CancellationToken cancellationToken = default) => ValueTask.FromResult(Allowed);
    }

    private sealed class RecordingWebSocket : WebSocket
    {
        private WebSocketState _state = WebSocketState.Open;
        private string? _reason;
        public TaskCompletionSource<bool> FirstSend { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int SendCount { get; private set; }
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => _reason;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;
        public override void Abort() => _state = WebSocketState.Aborted;
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        { _reason = statusDescription; _state = WebSocketState.Closed; return Task.CompletedTask; }
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => CloseAsync(closeStatus, statusDescription, cancellationToken);
        public override void Dispose() => _state = WebSocketState.Closed;
        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); throw new InvalidOperationException(); }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        { SendCount++; FirstSend.TrySetResult(true); return Task.CompletedTask; }
    }
    [Fact]
    public async Task RealtimeHubSeparatesApplicationsForTheSamePrincipal()
    {
        var hub = new MessagingRealtimeHub(Options.Create(new MessagingHostingOptions { UseAuthenticatedApplicationId = true }));
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        using var first = hub.RegisterConnection(tenant, principal, null, default, "app-a");
        using var second = hub.RegisterConnection(tenant, principal, null, default, "app-b");
        var message = new MessagingEventEnvelope(1, "event", MessagingEventTypes.MessageCommitted, tenant, null, 1, "cursor", DateTimeOffset.UtcNow, "{}");
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await hub.PublishToPrincipalAsync(tenant, principal, message));
        await hub.PublishToApplicationPrincipalAsync(tenant, "app-a", principal, message);
        Assert.True(first.Reader.TryRead(out var delivered));
        Assert.Equal("event", delivered!.EventId);
        Assert.False(second.Reader.TryRead(out _));
    }

    [Theory]
    [InlineData("?access_token=secret")]
    [InlineData("?token=secret")]
    [InlineData("?bearer=secret")]
    public async Task HandleAsync_RejectsTokensInQueryString(string queryString)
    {
        var services = new ServiceCollection();
        services.AddOpenConnectMessagingHosting(o => o.Enabled = true);
        using var sp = services.BuildServiceProvider();

        var context = new DefaultHttpContext { RequestServices = sp };
        context.Request.QueryString = new QueryString(queryString);

        await MessagingRealtimeWebSocketHandler.HandleAsync(context, CancellationToken.None);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
    }

    [Fact]
    public async Task HandleAsync_Returns503WhenDisabled()
    {
        var services = new ServiceCollection();
        services.AddOpenConnectMessagingHosting(o => o.Enabled = false);
        using var sp = services.BuildServiceProvider();

        var context = new DefaultHttpContext { RequestServices = sp };

        await MessagingRealtimeWebSocketHandler.HandleAsync(context, CancellationToken.None);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
    }

    [Fact]
    public void IsOriginAllowed_RejectsDisallowedCrossOriginBrowserRequest()
    {
        var options = new MessagingHostingOptions();
        options.AllowedWebSocketOrigins.Add("https://app.company.example");

        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("gateway.company.example");

        Assert.True(MessagingRealtimeWebSocketHandler.IsOriginAllowed(context, options, "https://app.company.example"));
        Assert.False(MessagingRealtimeWebSocketHandler.IsOriginAllowed(context, options, "https://evil.example"));
    }

    [Fact]
    public async Task WebSocketTicketService_EnforcesSingleUseExpiryAndOriginBinding()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-25T12:00:00Z"));
        var options = Options.Create(new MessagingHostingOptions { WebSocketTicketLifetime = TimeSpan.FromSeconds(30) });
        var service = new InMemoryMessagingWebSocketTicketService(options, clock);

        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());

        var issued = await service.IssueAsync(tenant, "app", principal, device, "https://app.company.example");

        // Wrong origin rejected (and single-use ticket consumed)
        var wrongOrigin = await service.TryConsumeAsync(issued.Ticket, "https://evil.example");
        Assert.Null(wrongOrigin);

        // Replay rejected
        var replay = await service.TryConsumeAsync(issued.Ticket, "https://app.company.example");
        Assert.Null(replay);

        // Valid single-use consume
        var issued2 = await service.IssueAsync(tenant, "app", principal, device, "https://app.company.example");
        var consumed = await service.TryConsumeAsync(issued2.Ticket, "https://app.company.example");
        Assert.NotNull(consumed);
        Assert.Equal(tenant, consumed!.TenantId);
        Assert.Equal(principal, consumed.PrincipalId);
        Assert.Equal(device, consumed.DeviceId);

        // Expired ticket rejected
        var issued3 = await service.IssueAsync(tenant, "app", principal, device, null);
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Null(await service.TryConsumeAsync(issued3.Ticket, null));
    }

    [Fact]
    public async Task RealtimeHub_DisconnectsSlowConsumerAndClosesRevokedDeviceImmediately()
    {
        var options = Options.Create(new MessagingHostingOptions { MaxWebSocketQueueDepth = 4 });
        var hub = new MessagingRealtimeHub(options);
        var tenant = new TenantId(Ulid.NewUlid());
        var otherTenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var device1 = new DeviceId(Ulid.NewUlid());
        var device2 = new DeviceId(Ulid.NewUlid());

        using var conn1 = hub.RegisterConnection(tenant, principal, device1, CancellationToken.None);
        using var conn2 = hub.RegisterConnection(tenant, principal, device2, CancellationToken.None);
        Assert.Equal(2, hub.ActiveConnectionCount);

        // Cross-tenant publish throws 403
        var crossTenantEvent = new MessagingEventEnvelope(1, "ev-x", MessagingEventTypes.MessageCommitted, otherTenant, null, 1, "c1", DateTimeOffset.UtcNow, "{}");
        await Assert.ThrowsAsync<MessagingDomainException>(async () =>
            await hub.PublishToPrincipalAsync(tenant, principal, crossTenantEvent));

        // Revoking device1 closes ONLY device1 immediately
        var closed = await hub.CloseDeviceConnectionsAsync(tenant, device1, "device_revoked");
        Assert.Equal(1, closed);
        Assert.True(conn1.Token.IsCancellationRequested);
        Assert.Equal("device_revoked", conn1.CloseReason);
        Assert.False(conn2.Token.IsCancellationRequested);

        // Overflowing conn2's bounded queue (capacity 4) disconnects slow consumer for replay
        for (var i = 1; i <= 5; i++)
        {
            var ev = new MessagingEventEnvelope(1, $"ev-{i}", MessagingEventTypes.MessageCommitted, tenant, null, i, $"c-{i}", DateTimeOffset.UtcNow, "{}");
            await hub.PublishToPrincipalAsync(tenant, principal, ev);
        }

        Assert.True(conn2.Token.IsCancellationRequested);
        Assert.Equal("slow_consumer_replay_required", conn2.CloseReason);
    }

    [Fact]
    public async Task HandleAsync_FailsClosedWith503_WhenDeviceEnrollmentStoreIsMissingForDeviceSession()
    {
        var services = new ServiceCollection();
        services.AddOpenConnectMessagingHosting(o => o.Enabled = true);
        using var sp = services.BuildServiceProvider();

        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());

        var context = new DefaultHttpContext { RequestServices = sp };
        context.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpWebSocketFeature>(new FakeWebSocketFeature());
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("tenant_id", tenant.Value.ToString()),
            new Claim("application_id", "openconnect"),
            new Claim(ClaimTypes.NameIdentifier, principal.Value.ToString()),
            new Claim("device_id", device.Value.ToString())
        ], "Test"));

        await MessagingRealtimeWebSocketHandler.HandleAsync(context, CancellationToken.None);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
    }

    [Fact]
    public async Task HandleAsync_FailsClosedWith503_WhenRealtimeHubIsMissing()
    {
        var services = new ServiceCollection();
        services.Configure<MessagingHostingOptions>(o => o.Enabled = true);
        using var sp = services.BuildServiceProvider();

        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());

        var context = new DefaultHttpContext { RequestServices = sp };
        context.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpWebSocketFeature>(new FakeWebSocketFeature());
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("tenant_id", tenant.Value.ToString()),
            new Claim("application_id", "openconnect"),
            new Claim(ClaimTypes.NameIdentifier, principal.Value.ToString())
        ], "Test"));

        await MessagingRealtimeWebSocketHandler.HandleAsync(context, CancellationToken.None);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, context.Response.StatusCode);
    }

    [Fact]
    public void Application_binding_requires_consistent_authenticated_claims()
    {
        static ClaimsPrincipal Principal(params Claim[] claims) => new(new ClaimsIdentity(claims, "Test"));
        Assert.False(MessagingIdentityBinding.HasApplication(Principal(), "app"));
        Assert.True(MessagingIdentityBinding.HasApplication(Principal(new Claim("application_id", "app"), new Claim("app_id", "app")), "app"));
        Assert.False(MessagingIdentityBinding.HasApplication(Principal(new Claim("application_id", "app"), new Claim("azp", "other")), "app"));
        Assert.False(MessagingIdentityBinding.HasApplication(new ClaimsPrincipal(new ClaimsIdentity([new Claim("application_id", "app")])), "app"));
        Assert.True(MessagingIdentityBinding.TryGetApplication(Principal(new Claim("application_id", "app"), new Claim("app_id", "app")), out var application));
        Assert.Equal("app", application);
        Assert.False(MessagingIdentityBinding.TryGetApplication(Principal(), out _));
        Assert.False(MessagingIdentityBinding.TryGetApplication(Principal(new Claim("application_id", "app"), new Claim("azp", "other")), out _));
        Assert.False(MessagingIdentityBinding.TryGetApplication(Principal(new Claim("application_id", "bad app")), out _));
    }

    [Fact]
    public void Credential_expiry_requires_valid_consistent_unix_time_claims()
    {
        static ClaimsPrincipal Principal(params Claim[] claims) => new(new ClaimsIdentity(claims, "Test"));
        Assert.True(MessagingIdentityBinding.TryGetCredentialExpiry(Principal(), out var absent));
        Assert.Null(absent);
        Assert.True(MessagingIdentityBinding.TryGetCredentialExpiry(Principal(new Claim("exp", "2000000000")), out var expiry));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(2000000000), expiry);
        Assert.False(MessagingIdentityBinding.TryGetCredentialExpiry(Principal(new Claim("exp", "bad")), out _));
        Assert.False(MessagingIdentityBinding.TryGetCredentialExpiry(Principal(new Claim("exp", "2000000000"), new Claim("exp", "2000000001")), out _));
    }

    [Fact]
    public async Task HandleAsync_RejectsTicketIssuedForDifferentApplication()
    {
        var services = new ServiceCollection();
        services.AddOpenConnectMessagingHosting(o => { o.Enabled = true; o.ApplicationId = "app"; });
        using var sp = services.BuildServiceProvider();
        var tickets = sp.GetRequiredService<IMessagingWebSocketTicketService>();
        var ticket = await tickets.IssueAsync(new TenantId(Ulid.NewUlid()), "other-app", new PrincipalId(Ulid.NewUlid()), null, null);
        var context = new DefaultHttpContext { RequestServices = sp };
        context.Request.QueryString = new QueryString("?ticket=" + ticket.Ticket);
        context.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpWebSocketFeature>(new FakeWebSocketFeature());
        await MessagingRealtimeWebSocketHandler.HandleAsync(context, CancellationToken.None);
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    [Fact]
    public async Task HandleAsync_RejectsAuthenticatedPrincipalWithoutApplicationClaim()
    {
        var services = new ServiceCollection();
        services.AddOpenConnectMessagingHosting(o => o.Enabled = true);
        using var sp = services.BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = sp };
        context.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpWebSocketFeature>(new FakeWebSocketFeature());
        context.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("tenant_id", Ulid.NewUlid().ToString()),
            new Claim(ClaimTypes.NameIdentifier, Ulid.NewUlid().ToString())], "Test"));
        await MessagingRealtimeWebSocketHandler.HandleAsync(context, CancellationToken.None);
        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
    }

    [Fact]
    public void Device_validation_capacity_fails_closed_and_recovers_after_lease_release()
    {
        var gate = new MessagingDeviceValidationGate(2);
        using var first = gate.TryAcquire();
        var second = gate.TryAcquire();
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Null(gate.TryAcquire());
        second!.Dispose();
        second.Dispose();
        using var recovered = gate.TryAcquire();
        Assert.NotNull(recovered);
        Assert.Null(gate.TryAcquire());
    }

    private sealed class FakeWebSocketFeature : Microsoft.AspNetCore.Http.Features.IHttpWebSocketFeature
    {
        public bool IsWebSocketRequest => true;
        public Task<System.Net.WebSockets.WebSocket> AcceptAsync(Microsoft.AspNetCore.Http.WebSocketAcceptContext context) =>
            throw new InvalidOperationException("WebSocket must not be accepted when fail-closed precondition fails.");
    }

    private sealed class InspectIdentityFeature(HttpContext context, PrincipalId expected) : Microsoft.AspNetCore.Http.Features.IHttpWebSocketFeature
    {
        public bool IsWebSocketRequest => true;
        public bool Reached { get; private set; }
        public Task<WebSocket> AcceptAsync(Microsoft.AspNetCore.Http.WebSocketAcceptContext acceptContext)
        {
            Reached = true;
            Assert.True(context.User.Identity?.IsAuthenticated);
            Assert.Equal(expected.Value.ToString(), context.User.FindFirstValue(ClaimTypes.NameIdentifier));
            Assert.Equal("app", context.User.FindFirstValue("application_id"));
            throw new InvalidOperationException("Test observed the identity before the upgrade.");
        }
    }

    private sealed class FakeTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }
}
