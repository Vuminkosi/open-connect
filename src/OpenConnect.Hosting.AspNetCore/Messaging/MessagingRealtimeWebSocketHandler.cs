using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Abstractions.Serialization;

namespace OpenConnect.Hosting.AspNetCore.Messaging;

/// <summary>
/// User/device-scoped multiplexed WebSocket handler for <c>WSS /openconnect/v1/messaging/realtime</c>.
/// Independent of active chat/composer state; forbids access tokens in query strings; enforces origin
/// validation, device revocation checks, bounded per-connection send queues, and heartbeats.
/// </summary>
public static class MessagingRealtimeWebSocketHandler
{
    public const string SubProtocol = "openconnect.messaging.v1";
    private const int MaxInboundFrameBytes = 32 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = OpenConnectMessagingJson.CreateOptions();

    public static async Task HandleAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var options = context.RequestServices.GetService<IOptions<MessagingHostingOptions>>()?.Value;
        if (options is null || !options.Enabled)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        // Security gate: NEVER accept access/bearer tokens in query strings (leaks into proxy/server logs).
        if (context.Request.Query.ContainsKey("access_token") ||
            context.Request.Query.ContainsKey("token") ||
            context.Request.Query.ContainsKey("bearer"))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var origin = context.Request.Headers.Origin.FirstOrDefault();
        if (!IsOriginAllowed(context, options, origin))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        TenantId tenantId;
        PrincipalId principalId;
        DeviceId? deviceId = null;
        DateTimeOffset? credentialExpiry = null;
        ClaimsPrincipal? authorizationPrincipal = null;
        var timeProvider = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;

        var ticketParam = context.Request.Query["ticket"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(ticketParam))
        {
            var ticketService = context.RequestServices.GetService<IMessagingWebSocketTicketService>();
            if (ticketService is null)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }

            var ticket = await ticketService.TryConsumeAsync(ticketParam, origin, cancellationToken).ConfigureAwait(false);
            if (ticket is null || !MessagingIdentityBinding.ValidApplication(ticket.ApplicationId) ||
                (!options.UseAuthenticatedApplicationId && !string.Equals(ticket.ApplicationId, options.ApplicationId, StringComparison.Ordinal)) ||
                ticket.TenantId.Value == default || ticket.PrincipalId.Value == default ||
                ticket.ExpiresAtUtc <= timeProvider.GetUtcNow() || ticket.CredentialExpiresAtUtc <= timeProvider.GetUtcNow())
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            tenantId = ticket.TenantId;
            principalId = ticket.PrincipalId;
            deviceId = ticket.DeviceId;
            credentialExpiry = ticket.CredentialExpiresAtUtc;
            authorizationPrincipal = ticket.AuthorizationPrincipal;
            if (options.UseAuthenticatedApplicationId)
                options = options.ForApplication(ticket.ApplicationId);
        }
        else
        {
            authorizationPrincipal = context.User;
            if (options.UseAuthenticatedApplicationId)
            {
                if (!MessagingIdentityBinding.TryGetApplication(context.User, out var applicationId))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
                options = options.ForApplication(applicationId);
            }
            if (!MessagingIdentityBinding.HasApplication(context.User, options.ApplicationId) ||
                !TryExtractIdentity(context.User, out tenantId, out principalId, out deviceId) ||
                !MessagingIdentityBinding.TryGetCredentialExpiry(context.User, out credentialExpiry) ||
                credentialExpiry <= timeProvider.GetUtcNow())
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
        }

        if (options.RequireRealtimeCredentialValidation)
        {
            var validator = context.RequestServices.GetService<IMessagingRealtimeCredentialValidator>();
            if (validator is null || authorizationPrincipal is null ||
                !MessagingIdentityBinding.HasApplication(authorizationPrincipal, options.ApplicationId) ||
                !TryExtractIdentity(authorizationPrincipal, out var boundTenant, out var boundPrincipal, out var boundDevice) ||
                boundTenant != tenantId || boundPrincipal != principalId || boundDevice != deviceId ||
                !MessagingIdentityBinding.TryGetCredentialExpiry(authorizationPrincipal, out var boundExpiry) || boundExpiry != credentialExpiry)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            try
            {
                if (!await CheckAuthorizationAsync(context.RequestServices.GetRequiredService<IServiceScopeFactory>(), authorizationPrincipal, cancellationToken).ConfigureAwait(false))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch { context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable; return; }
        }

        // Verify device is enrolled, owned by the authenticated principal, and not revoked before accepting the WebSocket upgrade.
        // Fail closed if the device enrollment store is missing when a device-bound session connects.
        if (deviceId.HasValue)
        {
            var deviceStore = context.RequestServices.GetService<IDeviceEnrollmentStore>();
            if (deviceStore is null)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }

            var device = await deviceStore.GetDeviceAsync(tenantId, deviceId.Value, cancellationToken).ConfigureAwait(false);
            if (device is null ||
                device.TenantId != tenantId ||
                !string.Equals(device.ApplicationId, options.ApplicationId, StringComparison.Ordinal) ||
                device.PrincipalId != principalId ||
                device.Status != DeviceStatus.Verified)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
        }

        // Ticket-authenticated upgrades have no bearer header. Make the verified ticket
        // identity available to request-scoped authorization checks during the socket lifetime.
        if (!string.IsNullOrWhiteSpace(ticketParam) && options.RequireRealtimeCredentialValidation && authorizationPrincipal is not null)
            context.User = authorizationPrincipal;

        // Fail closed if the realtime hub is missing rather than admitting a heartbeat-only session.
        var hub = context.RequestServices.GetService<IMessagingRealtimeHub>() as MessagingRealtimeHub;
        if (hub is null)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        var acceptedProtocol = context.WebSockets.WebSocketRequestedProtocols.Contains(SubProtocol, StringComparer.Ordinal)
            ? SubProtocol
            : null;

        using var socket = acceptedProtocol is not null
            ? await context.WebSockets.AcceptWebSocketAsync(acceptedProtocol).ConfigureAwait(false)
            : await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);

        var scopeFactory = context.RequestServices.GetRequiredService<IServiceScopeFactory>();
        await PumpConnectionAsync(socket, hub, tenantId, principalId, deviceId, options, timeProvider, cancellationToken, scopeFactory, credentialExpiry, authorizationPrincipal).ConfigureAwait(false);
    }

    internal static async Task PumpConnectionAsync(
        WebSocket socket,
        MessagingRealtimeHub hub,
        TenantId tenantId,
        PrincipalId principalId,
        DeviceId? deviceId,
        MessagingHostingOptions options,
        TimeProvider timeProvider,
        CancellationToken cancellationToken,
        IServiceScopeFactory? scopeFactory = null,
        DateTimeOffset? credentialExpiry = null,
        ClaimsPrincipal? authorizationPrincipal = null)
    {
        ArgumentNullException.ThrowIfNull(hub);
        if (options.RequireRealtimeCredentialValidation && (scopeFactory is null || authorizationPrincipal is null))
        {
            await SafeCloseAsync(socket, WebSocketCloseStatus.PolicyViolation, "authorization_unavailable").ConfigureAwait(false);
            return;
        }
        var registration = hub.TryRegisterConnection(tenantId, principalId, deviceId, cancellationToken, options.ApplicationId);
        if (registration is null)
        {
            await SafeCloseAsync(socket, WebSocketCloseStatus.EndpointUnavailable, "delivery_unavailable_replay_required").ConfigureAwait(false);
            return;
        }
        var connToken = registration.Token;

        try
        {
            var sendTask = SendLoopAsync(socket, registration, options.WebSocketHeartbeatInterval, timeProvider, connToken, scopeFactory, options.ApplicationId,
                options.RequireRealtimeCredentialValidation ? authorizationPrincipal : null, options.UseAuthenticatedApplicationId);
            // Device revocation cancels the send/monitor loops but must not abort the socket's
            // pending receive before the close frame is sent.
            var receiveTask = ReceiveLoopAsync(socket, cancellationToken);
            var validationTask = deviceId.HasValue && scopeFactory is not null
                ? MonitorDeviceAsync(registration, options, scopeFactory, timeProvider, connToken)
                : Task.Delay(Timeout.InfiniteTimeSpan, connToken);

            var expiryTask = credentialExpiry.HasValue
                ? MonitorCredentialExpiryAsync(registration, credentialExpiry.Value, timeProvider, connToken)
                : Task.Delay(Timeout.InfiniteTimeSpan, connToken);
            var credentialTask = options.RequireRealtimeCredentialValidation && scopeFactory is not null && authorizationPrincipal is not null
                ? MonitorAuthorizationAsync(registration, options, scopeFactory, authorizationPrincipal, timeProvider, connToken)
                : Task.Delay(Timeout.InfiniteTimeSpan, connToken);
            await Task.WhenAny(sendTask, receiveTask, validationTask, expiryTask, credentialTask).ConfigureAwait(false);

            if (registration.CloseReason is { } closeReason && socket.State == WebSocketState.Open)
            {
                var closeStatus = closeReason == "credential_expired" ? (WebSocketCloseStatus)4401 :
                    closeReason == "device_revoked" ? (WebSocketCloseStatus)4403 :
                    closeReason == "authorization_unavailable" ? WebSocketCloseStatus.InternalServerError : WebSocketCloseStatus.PolicyViolation;
                await SafeCloseAsync(socket, closeStatus, closeReason).ConfigureAwait(false);
            }
            else if (socket.State == WebSocketState.Open)
            {
                await SafeCloseAsync(socket, WebSocketCloseStatus.NormalClosure, "closed").ConfigureAwait(false);
            }
        }
        finally
        {
            registration.RequestClose("connection_closed");
            hub.UnregisterConnection(registration.ConnectionId);
        }
    }

    private static async Task SendLoopAsync(
        WebSocket socket,
        MessagingRealtimeHub.RealtimeConnection connection,
        TimeSpan heartbeatInterval,
        TimeProvider timeProvider,
        CancellationToken token,
        IServiceScopeFactory? scopeFactory,
        string applicationId,
        ClaimsPrincipal? authorizationPrincipal,
        bool enforceRecipientAuthorization)
    {
        var interval = heartbeatInterval <= TimeSpan.Zero ? TimeSpan.FromSeconds(30) : heartbeatInterval;
        while (socket.State == WebSocketState.Open && !token.IsCancellationRequested)
        {
            using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(token);
            var readTask = connection.Reader.WaitToReadAsync(heartbeatCts.Token).AsTask();
            var delayTask = Task.Delay(interval, timeProvider, heartbeatCts.Token);

            var winner = await Task.WhenAny(readTask, delayTask).ConfigureAwait(false);
            await heartbeatCts.CancelAsync().ConfigureAwait(false);

            if (token.IsCancellationRequested)
                break;

            if (winner == readTask)
            {
                if (!await readTask.ConfigureAwait(false))
                    break;

                while (connection.Reader.TryRead(out var envelope))
                {
                    if (socket.State != WebSocketState.Open || token.IsCancellationRequested)
                        return;

                    if (authorizationPrincipal is not null && scopeFactory is not null &&
                        !await CheckAuthorizationAsync(scopeFactory, authorizationPrincipal, token).ConfigureAwait(false))
                    {
                        connection.RequestClose("authorization_unavailable");
                        return;
                    }

                    if (connection.DeviceId.HasValue && scopeFactory is not null)
                    {
                        var reason = await CheckDeviceAsync(connection, applicationId, scopeFactory, token).ConfigureAwait(false);
                        if (reason is not null)
                        {
                            connection.RequestClose(reason);
                            return;
                        }
                    }
                    if (enforceRecipientAuthorization && (authorizationPrincipal is null || scopeFactory is null ||
                        !await CheckEventAuthorizationAsync(scopeFactory, connection, applicationId, envelope, token).ConfigureAwait(false)))
                    {
                        connection.RequestClose("authorization_unavailable");
                        return;
                    }
                    var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, JsonOptions);
                    await socket.SendAsync(bytes, WebSocketMessageType.Text, true, token).ConfigureAwait(false);
                }
            }
            else
            {
                var heartbeat = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    schemaVersion = 1,
                    type = "messaging.heartbeat",
                    occurredAt = timeProvider.GetUtcNow()
                }, JsonOptions);
                await socket.SendAsync(heartbeat, WebSocketMessageType.Text, true, token).ConfigureAwait(false);
            }
        }
    }

    private static async Task MonitorAuthorizationAsync(MessagingRealtimeHub.RealtimeConnection connection,
        MessagingHostingOptions options, IServiceScopeFactory scopeFactory, ClaimsPrincipal principal, TimeProvider clock, CancellationToken token)
    {
        var interval = options.WebSocketDeviceValidationInterval;
        if (interval < TimeSpan.FromMilliseconds(100) || interval > TimeSpan.FromSeconds(30))
            interval = TimeSpan.FromSeconds(5);
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(interval, clock, token).ConfigureAwait(false);
                if (!await CheckAuthorizationAsync(scopeFactory, principal, token).ConfigureAwait(false))
                {
                    connection.RequestClose("authorization_unavailable");
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static async ValueTask<bool> CheckAuthorizationAsync(IServiceScopeFactory scopeFactory, ClaimsPrincipal principal, CancellationToken token)
    {
        var permit = MessagingDeviceValidationGate.Shared.TryAcquire();
        if (permit is null)
            return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        var check = ReadAuthorizationAsync(scopeFactory, principal, timeout.Token, permit);
        try
        { return await check.WaitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { ObserveFailure(check); throw; }
        catch { ObserveFailure(check); return false; }
    }

    private static async Task<bool> ReadAuthorizationAsync(IServiceScopeFactory scopeFactory, ClaimsPrincipal principal, CancellationToken token, IDisposable permit)
    {
        using var lease = permit;
        await using var scope = scopeFactory.CreateAsyncScope();
        var validator = scope.ServiceProvider.GetService<IMessagingRealtimeCredentialValidator>();
        return validator is not null && await validator.IsAuthorizedAsync(principal, token).ConfigureAwait(false);
    }

    private static async Task MonitorCredentialExpiryAsync(
        MessagingRealtimeHub.RealtimeConnection connection, DateTimeOffset expiry, TimeProvider timeProvider, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var remaining = expiry - timeProvider.GetUtcNow();
                if (remaining <= TimeSpan.Zero)
                {
                    connection.RequestClose("credential_expired");
                    return;
                }
                await Task.Delay(remaining > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : remaining, timeProvider, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static async Task MonitorDeviceAsync(
        MessagingRealtimeHub.RealtimeConnection connection, MessagingHostingOptions options,
        IServiceScopeFactory scopeFactory, TimeProvider timeProvider, CancellationToken token)
    {
        var interval = options.WebSocketDeviceValidationInterval;
        if (interval < TimeSpan.FromMilliseconds(100) || interval > TimeSpan.FromSeconds(30))
            interval = TimeSpan.FromSeconds(5);
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(interval, timeProvider, token).ConfigureAwait(false);
                var reason = await CheckDeviceAsync(connection, options.ApplicationId, scopeFactory, token).ConfigureAwait(false);
                if (reason is not null)
                {
                    connection.RequestClose(reason);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static async ValueTask<string?> CheckDeviceAsync(
        MessagingRealtimeHub.RealtimeConnection connection, string applicationId, IServiceScopeFactory scopeFactory, CancellationToken token)
    {
        if (connection.DeviceId is not { } deviceId)
            return null;
        var permit = MessagingDeviceValidationGate.Shared.TryAcquire();
        if (permit is null)
            return "authorization_unavailable";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        var check = ReadDeviceAsync(connection.TenantId, deviceId, connection.PrincipalId, applicationId, scopeFactory, timeout.Token, permit);
        try
        {
            return await check.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            ObserveFailure(check);
            throw;
        }
        catch (Exception)
        {
            // A non-cooperative store may continue after the deadline. Its own scope stays alive
            // until it finishes; observe any eventual failure without blocking the socket closure.
            ObserveFailure(check);
            return "authorization_unavailable";
        }
    }

    private static void ObserveFailure(Task task) =>
        _ = task.ContinueWith(static result => { _ = result.Exception; }, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private static async ValueTask<bool> CheckEventAuthorizationAsync(IServiceScopeFactory scopes,
        MessagingRealtimeHub.RealtimeConnection connection, string applicationId, MessagingEventEnvelope envelope, CancellationToken token)
    {
        var permit = MessagingDeviceValidationGate.Shared.TryAcquire();
        if (permit is null)
            return false;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        var actor = new MessagingActor(connection.TenantId, applicationId, ParticipantKind.Human,
            connection.PrincipalId, null, connection.DeviceId);
        var check = CheckEventWithPermitAsync(scopes, actor, envelope, timeout.Token, permit);
        try
        { return await check.WaitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { ObserveFailure(check); throw; }
        catch { ObserveFailure(check); return false; }
    }

    private static async Task<bool> CheckEventWithPermitAsync(IServiceScopeFactory scopes, MessagingActor actor,
        MessagingEventEnvelope envelope, CancellationToken token, IDisposable permit)
    {
        using var lease = permit;
        return await MessagingRealtimeEventAuthorization.IsAllowedAsync(scopes, actor, envelope, token).ConfigureAwait(false);
    }

    private static async Task<string?> ReadDeviceAsync(
        TenantId tenantId, DeviceId deviceId, PrincipalId principalId, string applicationId,
        IServiceScopeFactory scopeFactory, CancellationToken token, IDisposable permit)
    {
        using var lease = permit;
        await using var scope = scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetService<IDeviceEnrollmentStore>();
        if (store is null)
            return "authorization_unavailable";
        var device = await store.GetDeviceAsync(tenantId, deviceId, token).ConfigureAwait(false);
        return device is not null && device.TenantId == tenantId && device.ApplicationId == applicationId &&
            device.PrincipalId == principalId && device.Status == DeviceStatus.Verified ? null : "device_revoked";
    }

    private static async Task ReceiveLoopAsync(WebSocket socket, CancellationToken token)
    {
        var buffer = new byte[MaxInboundFrameBytes];
        try
        {
            while (socket.State == WebSocketState.Open && !token.IsCancellationRequested)
            {
                var result = await socket.ReceiveAsync(buffer, token).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                    break;
                if (!result.EndOfMessage || result.Count > MaxInboundFrameBytes)
                {
                    await SafeCloseAsync(socket, WebSocketCloseStatus.MessageTooBig, "frame_too_large").ConfigureAwait(false);
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (WebSocketException) { }
    }

    private static async Task SafeCloseAsync(WebSocket socket, WebSocketCloseStatus status, string description)
    {
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await socket.CloseAsync(status, description, cts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // Best-effort close on teardown.
        }
    }

    internal static bool IsOriginAllowed(HttpContext context, MessagingHostingOptions options, string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin))
        {
            // Non-browser native mobile/desktop clients may omit Origin when using Bearer/ticket auth.
            return true;
        }

        if (options.AllowedWebSocketOrigins.Count > 0)
            return options.AllowedWebSocketOrigins.Contains(origin.Trim());

        if (!Uri.TryCreate(origin, UriKind.Absolute, out var originUri))
            return false;

        var host = context.Request.Host;
        if (!host.HasValue)
            return false;

        var expectedScheme = context.Request.Scheme;
        var originPort = originUri.IsDefaultPort ? (int?)null : originUri.Port;
        return string.Equals(originUri.Scheme, expectedScheme, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(originUri.Host, host.Host, StringComparison.OrdinalIgnoreCase) &&
               originPort == host.Port;
    }

    private static bool TryExtractIdentity(ClaimsPrincipal user, out TenantId tenantId, out PrincipalId principalId, out DeviceId? deviceId)
    {
        tenantId = default;
        principalId = default;
        deviceId = null;

        var tenantClaim = user.FindFirstValue("tenant_id");
        var principalClaim = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub");
        if (!TryParseUlid(tenantClaim, out var tenantUlid) || !TryParseUlid(principalClaim, out var principalUlid))
            return false;

        tenantId = new TenantId(tenantUlid);
        principalId = new PrincipalId(principalUlid);

        var deviceClaim = user.FindFirstValue("device_id");
        if (!string.IsNullOrWhiteSpace(deviceClaim))
        {
            if (!TryParseUlid(deviceClaim, out var deviceUlid))
                return false;
            deviceId = new DeviceId(deviceUlid);
        }

        return true;
    }

    private static bool TryParseUlid(string? value, out Ulid ulid)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            ulid = default;
            return false;
        }
        try
        {
            ulid = Ulid.Parse(value);
            return true;
        }
        catch (FormatException)
        {
            ulid = default;
            return false;
        }
    }
}
