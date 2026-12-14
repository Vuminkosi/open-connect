using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Abstractions.Serialization;

namespace OpenConnect.Hosting.AspNetCore.Streaming;

/// <summary>
/// Configuration options for OpenConnect full-duplex session WebSocket event streaming.
/// Configure with <c>services.Configure&lt;SessionWebSocketOptions&gt;(...)</c>.
/// </summary>
public sealed class SessionWebSocketOptions
{
    /// <summary>
    /// Gets or sets the allowed origins for WebSocket connections (matched by scheme and authority).
    /// An empty list allows any origin. When non-empty, requests with a non-matching <c>Origin</c>
    /// header are rejected with HTTP 403.
    /// </summary>
    public IList<string> AllowedOrigins { get; set; } = new List<string>();

    /// <summary>
    /// Gets or sets whether requests without an <c>Origin</c> header (for example non-browser or
    /// server-to-server clients) are permitted when <see cref="AllowedOrigins"/> is non-empty.
    /// Defaults to <see langword="true"/>; set to <see langword="false"/> to reject missing-origin
    /// requests with HTTP 403.
    /// </summary>
    public bool AllowMissingOrigin { get; set; } = true;

    /// <summary>
    /// Gets or sets the maximum size in bytes of an incoming WebSocket message (default: 64 KB).
    /// Messages exceeding this limit close the connection with <see cref="WebSocketCloseStatus.MessageTooBig"/>.
    /// </summary>
    public int MaxIncomingMessageSize { get; set; } = 64 * 1024;

    /// <summary>
    /// Gets or sets the WebSocket keep-alive ping interval passed to <see cref="WebSocketAcceptContext"/>
    /// (default: 30 seconds).
    /// </summary>
    public TimeSpan KeepAliveInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets or sets the supported WebSocket subprotocol (default: <c>openconnect.v1</c>).
    /// </summary>
    public string SubProtocol { get; set; } = "openconnect.v1";
}

/// <summary>
/// Host-configurable settings for re-checking authorization while a session event WebSocket is open.
/// Configure with <c>services.Configure&lt;SessionStreamAuthorizationOptions&gt;(...)</c>.
/// </summary>
public sealed class SessionStreamAuthorizationOptions
{
    /// <summary>The smallest accepted <see cref="RecheckInterval"/>.</summary>
    public static readonly TimeSpan MinimumRecheckInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>The default <see cref="RecheckInterval"/>.</summary>
    public static readonly TimeSpan DefaultRecheckInterval = TimeSpan.FromSeconds(5);

    /// <summary>The default <see cref="ValidatorTimeout"/>.</summary>
    public static readonly TimeSpan DefaultValidatorTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Gets or sets how often session ownership and the optional validator are re-verified while streaming
    /// (default: 5 seconds). Values below <see cref="MinimumRecheckInterval"/> (100 ms) are raised to it.
    /// Authentication expiry is enforced on every poll iteration regardless of this interval.
    /// </summary>
    public TimeSpan RecheckInterval { get; set; } = DefaultRecheckInterval;

    /// <summary>
    /// Gets or sets the maximum time one <see cref="ISessionStreamAuthorizationValidator"/> call may take
    /// (default: 5 seconds). A call that exceeds it closes the stream with status 1011 (fail closed).
    /// Values that are zero or negative use the default.
    /// </summary>
    public TimeSpan ValidatorTimeout { get; set; } = DefaultValidatorTimeout;
}

/// <summary>
/// Optional host hook that re-authorizes an already established session event WebSocket.
/// Register an implementation in dependency injection to support revocation. The stream is closed with
/// WebSocket status 1008 (policy violation, reason "authorization revoked") when the hook returns
/// <see langword="false"/>, and with status 1011 (reason "authorization check failed") when it throws.
/// </summary>
public interface ISessionStreamAuthorizationValidator
{
    /// <summary>
    /// Returns whether the principal that opened the stream may still read the session.
    /// </summary>
    /// <param name="principal">The principal authenticated when the WebSocket was opened.</param>
    /// <param name="sessionId">The session being streamed.</param>
    /// <param name="cancellationToken">Cancelled when the connection ends.</param>
    ValueTask<bool> IsAuthorizedAsync(System.Security.Claims.ClaimsPrincipal principal, SessionId sessionId, CancellationToken cancellationToken);
}

/// <summary>
/// Handles authenticated full-duplex WebSocket session event streaming with origin verification,
/// monotonic cursor replay, live event delivery, backpressure, and revocation checking.
/// </summary>
internal static class SessionWebSocketHandler
{
    internal const string AuthenticationExpiredDescription = "authentication expired";
    internal const string AuthorizationRevokedDescription = "authorization revoked";
    internal const string AuthorizationCheckFailedDescription = "authorization check failed";

    /// <summary>
    /// Handles an incoming WebSocket request for session events streaming.
    /// </summary>
    public static async Task HandleAsync(
        HttpContext context,
        string sessionIdOrUuid,
        long? afterSequence,
        InMemorySessionStore sessionStore,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(sessionStore);

        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("Expected WebSocket upgrade request.", cancellationToken).ConfigureAwait(false);
            return;
        }

        var options = context.RequestServices.GetService<IOptions<SessionWebSocketOptions>>()?.Value
                      ?? new SessionWebSocketOptions();

        // 1. Origin verification
        if (options.AllowedOrigins.Count > 0)
        {
            var origin = context.Request.Headers["Origin"].ToString();
            if (string.IsNullOrEmpty(origin))
            {
                if (!options.AllowMissingOrigin)
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsync("Missing Origin header.", cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
            else
            {
                var originUri = Uri.TryCreate(origin, UriKind.Absolute, out var parsedOrigin) ? parsedOrigin : null;
                var originAllowed = false;
                if (originUri is not null)
                {
                    foreach (var allowed in options.AllowedOrigins)
                    {
                        if (Uri.TryCreate(allowed, UriKind.Absolute, out var allowedUri))
                        {
                            if (string.Equals(originUri.Scheme, allowedUri.Scheme, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(originUri.Authority, allowedUri.Authority, StringComparison.OrdinalIgnoreCase))
                            {
                                originAllowed = true;
                                break;
                            }
                        }
                    }
                }

                if (!originAllowed)
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    await context.Response.WriteAsync("Forbidden origin.", cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
        }

        // 2. Authentication claims
        if (!TryIdentity(context, out var tenantUlid, out var principalUlid))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsync("Missing tenant or principal claims.", cancellationToken).ConfigureAwait(false);
            return;
        }

        // 3. Resolve session identity (supports both ULID and Canonical UUID)
        Ulid sessionUlid;
        Guid sessionUuid = Guid.Empty;
        var isUuid = false;

        if (UlidTryParse(sessionIdOrUuid, out var parsedUlid))
        {
            sessionUlid = parsedUlid;
            var session = sessionStore.Get(sessionUlid);
            if (session is null || session.TenantId.Value != tenantUlid || session.PrincipalId.Value != principalUlid)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                await context.Response.WriteAsync("Session not found.", cancellationToken).ConfigureAwait(false);
                return;
            }
        }
        else if (Guid.TryParseExact(sessionIdOrUuid, "D", out sessionUuid) && sessionUuid != Guid.Empty)
        {
            isUuid = true;
            var tenantId = new TenantId(tenantUlid);
            var principalId = new PrincipalId(principalUlid);

            Ulid? mapped = null;
            var durable = context.RequestServices.GetService<IDurableSessionUuidResolver>();
            if (durable is not null)
            {
                var resolved = await durable.ResolveAsync(sessionUuid, tenantId, principalId, cancellationToken).ConfigureAwait(false);
                if (resolved is not null)
                    mapped = resolved.Value.Value;
            }

            if (mapped is null)
            {
                var sync = context.RequestServices.GetService<ISessionUuidResolver>();
                if (sync is null || !sync.TryResolve(sessionUuid, out var fallback))
                {
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    await context.Response.WriteAsync("Session not found.", cancellationToken).ConfigureAwait(false);
                    return;
                }
                mapped = fallback;
            }

            var session = sessionStore.Get(mapped.Value);
            if (session is null || session.TenantId.Value != tenantUlid || session.PrincipalId.Value != principalUlid)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                await context.Response.WriteAsync("Session not found.", cancellationToken).ConfigureAwait(false);
                return;
            }
            sessionUlid = mapped.Value;
        }
        else
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("Invalid session identity.", cancellationToken).ConfigureAwait(false);
            return;
        }

        // 4. Validate cursor
        var cursor = afterSequence ?? 0;
        if (cursor < 0)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("Invalid afterSequence cursor.", cancellationToken).ConfigureAwait(false);
            return;
        }

        // 5. Check subprotocol negotiation
        string? agreedSubProtocol = null;
        if (context.WebSockets.WebSocketRequestedProtocols.Contains(options.SubProtocol, StringComparer.OrdinalIgnoreCase))
        {
            agreedSubProtocol = options.SubProtocol;
        }

        var authenticationDeadline = await ResolveAuthenticationDeadlineAsync(context).ConfigureAwait(false);
        var timeProvider = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        var authorizationOptions = context.RequestServices.GetService<IOptions<SessionStreamAuthorizationOptions>>()?.Value
                                   ?? new SessionStreamAuthorizationOptions();
        var recheckInterval = authorizationOptions.RecheckInterval < SessionStreamAuthorizationOptions.MinimumRecheckInterval
            ? SessionStreamAuthorizationOptions.MinimumRecheckInterval
            : authorizationOptions.RecheckInterval;
        var validatorTimeout = authorizationOptions.ValidatorTimeout > TimeSpan.Zero
            ? authorizationOptions.ValidatorTimeout
            : SessionStreamAuthorizationOptions.DefaultValidatorTimeout;
        var validator = context.RequestServices.GetService<ISessionStreamAuthorizationValidator>();

        var acceptContext = new WebSocketAcceptContext
        {
            SubProtocol = agreedSubProtocol,
            KeepAliveInterval = options.KeepAliveInterval > TimeSpan.Zero ? options.KeepAliveInterval : null
        };
        using var webSocket = await context.WebSockets.AcceptWebSocketAsync(acceptContext).ConfigureAwait(false);
        var authenticatedSession = sessionStore.Get(sessionUlid)!;
        using var connection = sessionStore.RegisterBoundConnection(authenticatedSession);
        if (connection is null)
        {
            await webSocket.CloseAsync(WebSocketCloseStatus.PolicyViolation, "Unable to register session connection.", CancellationToken.None).ConfigureAwait(false);
            return;
        }
        var initialWindow = sessionStore.GetEventWindow(sessionUlid, cursor);
        var registered = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type = "registered",
            connectionId = connection.ConnectionId,
            sessionId = sessionIdOrUuid,
            oldestAvailableSequence = initialWindow.OldestAvailableSequence,
            replayGap = initialWindow.HasReplayGap
        }, OpenConnectHttpJson.CreateOptions());
        await webSocket.SendAsync(new ArraySegment<byte>(registered), WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);

        if (initialWindow.HasReplayGap)
        {
            var gapFrame = JsonSerializer.SerializeToUtf8Bytes(new
            {
                type = "replay_gap",
                sessionId = sessionIdOrUuid,
                requestedAfterSequence = cursor,
                oldestAvailableSequence = initialWindow.OldestAvailableSequence,
                retentionLimit = InMemoryEventJournal.DefaultEventLimit
            }, OpenConnectHttpJson.CreateOptions());
            await webSocket.SendAsync(new ArraySegment<byte>(gapFrame), WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
        }

        var logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(SessionWebSocketHandler));
        using var combinedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, context.RequestAborted);
        var token = combinedCts.Token;
        var nextRecheck = timeProvider.GetUtcNow() + recheckInterval;

        async ValueTask<bool> RevokedAsync()
        {
            var now = timeProvider.GetUtcNow();
            string? reason = null;
            var status = WebSocketCloseStatus.PolicyViolation;
            if (authenticationDeadline is { } deadline && now >= deadline)
            {
                reason = AuthenticationExpiredDescription;
            }
            else if (now >= nextRecheck)
            {
                nextRecheck = now + recheckInterval;
                var current = sessionStore.Get(sessionUlid);
                if (current is null || current.TenantId.Value != tenantUlid || current.PrincipalId.Value != principalUlid)
                {
                    reason = AuthorizationRevokedDescription;
                }
                else if (validator is not null)
                {
                    try
                    {
                        // Bound the call so a slow or hung validator cannot stall delivery or expiry enforcement.
                        // A timeout surfaces as TimeoutException (or a cancellation while the connection is
                        // still live) and takes the fail-closed path below.
                        using var validatorCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                        validatorCts.CancelAfter(validatorTimeout);
                        var authorized = await validator.IsAuthorizedAsync(context.User, current.Id, validatorCts.Token)
                            .AsTask().WaitAsync(validatorTimeout, token).ConfigureAwait(false);
                        if (!authorized)
                            reason = AuthorizationRevokedDescription;
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        // Fail closed; log only the exception type so no credential material can leak.
                        logger?.LogWarning("Session stream authorization validator failed ({ExceptionType}); closing stream.", ex.GetType().Name);
                        reason = AuthorizationCheckFailedDescription;
                        status = WebSocketCloseStatus.InternalServerError;
                    }
                }
            }

            if (reason is null)
                return false;

            if (webSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try
                {
                    using var closeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await webSocket.CloseOutputAsync(status, reason, closeTimeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException)
                {
                    // Peer already gone; the stream is closed either way.
                }
            }
            return true;
        }

        try
        {
            if (await RevokedAsync().ConfigureAwait(false))
                return;

            // Initial cursor replay: send all committed events > cursor
            var initialRecords = sessionStore.GetEvents(sessionUlid, cursor);
            var lastSentSequence = cursor;

            foreach (var record in initialRecords)
            {
                token.ThrowIfCancellationRequested();
                if (!sessionStore.IsInteractionEventForConnection(record, connection.ConnectionId))
                {
                    lastSentSequence = Math.Max(lastSentSequence, record.Sequence);
                    continue;
                }
                if (await RevokedAsync().ConfigureAwait(false))
                    return;
                var sent = await SendRecordAsync(webSocket, record, isUuid, sessionUuid, token).ConfigureAwait(false);
                if (!sent)
                    return;
                if (record.Sequence > lastSentSequence)
                {
                    lastSentSequence = record.Sequence;
                }
            }

            // Stream new events as they appear or incoming control messages
            var maxIncomingMessageSize = options.MaxIncomingMessageSize > 0 ? options.MaxIncomingMessageSize : 64 * 1024;
            var incomingBuffer = new byte[Math.Min(maxIncomingMessageSize, 4096)];
            var incomingMessageBytes = 0;
            var pollDelay = TimeSpan.FromMilliseconds(50);
            Task<WebSocketReceiveResult>? pendingReceive = null;

            while (webSocket.State == WebSocketState.Open && !token.IsCancellationRequested)
            {
                if (await RevokedAsync().ConfigureAwait(false))
                    return;

                pendingReceive ??= webSocket.ReceiveAsync(new ArraySegment<byte>(incomingBuffer), token);
                var delayTask = Task.Delay(pollDelay, token);

                var completedTask = await Task.WhenAny(pendingReceive, delayTask).ConfigureAwait(false);
                if (completedTask == pendingReceive)
                {
                    var receiveResult = await pendingReceive.ConfigureAwait(false);
                    pendingReceive = null;

                    if (receiveResult.MessageType == WebSocketMessageType.Close)
                    {
                        if (webSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                        {
                            await webSocket.CloseOutputAsync(
                                receiveResult.CloseStatus ?? WebSocketCloseStatus.NormalClosure,
                                receiveResult.CloseStatusDescription ?? "Closing",
                                CancellationToken.None).ConfigureAwait(false);
                        }
                        break;
                    }

                    incomingMessageBytes += receiveResult.Count;
                    if (incomingMessageBytes > maxIncomingMessageSize)
                    {
                        if (webSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                        {
                            await webSocket.CloseOutputAsync(
                                WebSocketCloseStatus.MessageTooBig,
                                "Incoming message exceeds maximum allowed size.",
                                CancellationToken.None).ConfigureAwait(false);
                        }
                        return;
                    }

                    if (receiveResult.EndOfMessage)
                        incomingMessageBytes = 0;
                    // Handle client messages if needed (e.g. ping/ack)
                }

                // 2. Poll for new session events monotonically
                var nextRecords = sessionStore.GetEvents(sessionUlid, lastSentSequence);
                foreach (var record in nextRecords)
                {
                    token.ThrowIfCancellationRequested();
                    if (!sessionStore.IsInteractionEventForConnection(record, connection.ConnectionId))
                    {
                        lastSentSequence = Math.Max(lastSentSequence, record.Sequence);
                        continue;
                    }
                    if (await RevokedAsync().ConfigureAwait(false))
                        return;
                    var sent = await SendRecordAsync(webSocket, record, isUuid, sessionUuid, token).ConfigureAwait(false);
                    if (!sent)
                        return;
                    if (record.Sequence > lastSentSequence)
                    {
                        lastSentSequence = record.Sequence;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Normal abort or client disconnect
        }
        catch (WebSocketException ex) when (ex.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely)
        {
            // Client closed connection without handshake
        }
        finally
        {
            if (webSocket.State == WebSocketState.Open)
            {
                try
                {
                    await webSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Session stream closed", CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore close exceptions during disposal
                }
            }
        }
    }

    private static async Task<DateTimeOffset?> ResolveAuthenticationDeadlineAsync(HttpContext context)
    {
        try
        {
            var result = await context.AuthenticateAsync().ConfigureAwait(false);
            if (result.Succeeded && result.Properties?.ExpiresUtc is { } expires)
                return expires;
        }
        catch (InvalidOperationException)
        {
            // No default authenticate scheme; fall back to the exp claim.
        }

        var exp = context.User.FindFirst("exp")?.Value;
        if (long.TryParse(exp, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            && seconds >= DateTimeOffset.MinValue.ToUnixTimeSeconds() && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        return null;
    }

    private static readonly JsonSerializerOptions CanonicalJsonOptions = CreateCanonicalJsonOptions();

    private static JsonSerializerOptions CreateCanonicalJsonOptions()
    {
        var options = OpenConnectHttpJson.CreateOptions();
        options.Converters.Add(new ZuluDateTimeOffsetConverter());
        return options;
    }

    private sealed class ZuluDateTimeOffsetConverter : System.Text.Json.Serialization.JsonConverter<DateTimeOffset>
    {
        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => reader.GetDateTimeOffset();

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
        {
            var text = value.UtcDateTime.ToString("o", System.Globalization.CultureInfo.InvariantCulture);
            if (text.EndsWith("Z", StringComparison.Ordinal) && text.Contains('.'))
                text = text.TrimEnd('Z').TrimEnd('0').TrimEnd('.') + "Z";
            writer.WriteStringValue(text);
        }
    }

    private static async Task<bool> SendRecordAsync(
        WebSocket webSocket,
        EventRecord record,
        bool isUuid,
        Guid sessionUuid,
        CancellationToken token)
    {
        if (webSocket.State != WebSocketState.Open)
            return false;

        byte[] payloadBytes;
        if (isUuid)
        {
            if (!CanonicalEventEndpointAdapter.TryToCanonical(record, sessionUuid, out var canonical) || canonical is null)
            {
                // Non-projectable legacy record on canonical route: never skip silently (contract EVENT-V1-PUBLIC).
                // Emit an explicit error control frame carrying the withheld sequence and the same problem type as HTTP 422.
                var errorFrame = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    type = "error",
                    problemType = "https://openconnect.dev/problems/legacy-event-without-canonical-identity",
                    status = StatusCodes.Status422UnprocessableEntity,
                    title = "A stored event lacks genuine canonical identity and cannot be projected.",
                    sessionId = sessionUuid.ToString("D"),
                    sequence = record.Sequence
                }, OpenConnectHttpJson.CreateOptions());
                await webSocket.SendAsync(
                    new ArraySegment<byte>(errorFrame),
                    WebSocketMessageType.Text,
                    endOfMessage: true,
                    token).ConfigureAwait(false);
                return true;
            }
            var json = JsonSerializer.Serialize(canonical, CanonicalJsonOptions);
            payloadBytes = Encoding.UTF8.GetBytes(json);
        }
        else
        {
            var json = JsonSerializer.Serialize(record, OpenConnectHttpJson.CreateOptions());
            payloadBytes = Encoding.UTF8.GetBytes(json);
        }

        await webSocket.SendAsync(
            new ArraySegment<byte>(payloadBytes),
            WebSocketMessageType.Text,
            endOfMessage: true,
            token).ConfigureAwait(false);

        return true;
    }

    private static bool TryIdentity(HttpContext context, out Ulid tenant, out Ulid principal)
    {
        var tenantValid = UlidTryParse(context.User.FindFirst("tenant_id")?.Value, out tenant);
        var principalValid = UlidTryParse(
            context.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
            ?? context.User.FindFirst("sub")?.Value,
            out principal);
        return tenantValid && principalValid;
    }

    private static bool UlidTryParse(string? text, out Ulid value)
    {
        try
        {
            var parsed = Ulid.Parse(text ?? string.Empty);
            if (parsed == default || !string.Equals(parsed.ToString(), text, StringComparison.Ordinal))
            {
                value = default;
                return false;
            }
            value = parsed;
            return true;
        }
        catch (FormatException)
        {
            value = default;
            return false;
        }
    }
}
