using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using OpenConnect.Abstractions.Messaging;

namespace OpenConnect.Client.Messaging;

/// <summary>Connection lifecycle state for <see cref="IMessagingRealtimeConnectionService"/>.</summary>
public enum MessagingRealtimeConnectionState
{
    Disconnected = 0,
    Connecting = 1,
    Connected = 2,
    Reconnecting = 3,
    Revoked = 4,
    Error = 5
}

/// <summary>Testable WebSocket transport abstraction used by <see cref="MessagingRealtimeConnectionService"/>.</summary>
public interface IMessagingRealtimeSocket : IAsyncDisposable
{
    WebSocketState State { get; }
    WebSocketCloseStatus? CloseStatus { get; }
    string? CloseStatusDescription { get; }

    ValueTask ConnectAsync(Uri uri, string subProtocol, CancellationToken cancellationToken);
    ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken);
    ValueTask CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken);
}

/// <summary>Configuration options for <see cref="MessagingRealtimeConnectionService"/>.</summary>
public sealed class MessagingRealtimeConnectionOptions
{
    public TimeSpan BaseReconnectDelay { get; set; } = TimeSpan.FromMilliseconds(500);
    public TimeSpan MaxReconnectDelay { get; set; } = TimeSpan.FromSeconds(30);
    public int MaxSeenEventIds { get; set; } = 4096;
    public int MaxReplayPagesPerCatchUp { get; set; } = 20;
    public int ReplayPageSize { get; set; } = 100;
    public Func<IMessagingRealtimeSocket>? SocketFactory { get; set; }
}

/// <summary>
/// Profile-bound realtime WebSocket connection service for OpenConnect IMessaging.
/// Acquires a fresh single-use ticket on every connect/reconnect, hydrates and merges replay/live events
/// monotonically, fences callbacks by profile epoch and socket generation, halts reconnect on terminal
/// revocation close codes, and bounds seen-event caches.
/// </summary>
public interface IMessagingRealtimeConnectionService : IAsyncDisposable
{
    MessagingRealtimeConnectionState State { get; }
    string? StatusMessage { get; }
    string? CurrentCursor { get; }
    long BoundProfileEpoch { get; }
    string? BoundProfileId { get; }
    long CurrentSocketGeneration { get; }

    event Action<long, string, MessagingRealtimeConnectionState, string?>? StateChanged;
    event Action<long, string, MessagingEventEnvelope>? EventReceived;

    ValueTask ConnectAsync(
        MessagingProfileIdentity profile,
        long profileEpoch,
        Func<CancellationToken, ValueTask<string>> accessTokenProvider,
        string? initialCursor = null,
        CancellationToken cancellationToken = default);

    ValueTask DisconnectAsync(CancellationToken cancellationToken = default);
}

/// <summary>Default implementation of <see cref="IMessagingRealtimeConnectionService"/>.</summary>
public sealed class MessagingRealtimeConnectionService : IMessagingRealtimeConnectionService
{
    public const string SubProtocol = "openconnect.messaging.v1";
    private const int MaxInboundFrameBytes = 64 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = OpenConnectMessagingJson.CreateOptions();

    private readonly IMessagingProfileManager _profileManager;
    private readonly IOpenConnectMessagingClient _messagingClient;
    private readonly MessagingRealtimeConnectionOptions _options;
    private readonly TimeProvider _timeProvider;

    private readonly object _gate = new();
    private readonly HashSet<string> _seenEventIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _seenEventOrder = new();

    private CancellationTokenSource? _generationCts;
    private Task? _pumpTask;
    private long _socketGeneration;
    private long _boundEpoch;
    private string? _boundProfileId;
    private string? _currentCursor;
    private MessagingRealtimeConnectionState _state = MessagingRealtimeConnectionState.Disconnected;
    private string? _statusMessage;
    private bool _disposed;

    public MessagingRealtimeConnectionService(
        IMessagingProfileManager profileManager,
        IOpenConnectMessagingClient messagingClient,
        MessagingRealtimeConnectionOptions? options = null,
        TimeProvider? timeProvider = null)
    {
        _profileManager = profileManager ?? throw new ArgumentNullException(nameof(profileManager));
        _messagingClient = messagingClient ?? throw new ArgumentNullException(nameof(messagingClient));
        _options = options ?? new MessagingRealtimeConnectionOptions();
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public MessagingRealtimeConnectionState State => _state;
    public string? StatusMessage => _statusMessage;
    public string? CurrentCursor => _currentCursor;
    public long BoundProfileEpoch => _boundEpoch;
    public string? BoundProfileId => _boundProfileId;
    public long CurrentSocketGeneration => Interlocked.Read(ref _socketGeneration);

    public event Action<long, string, MessagingRealtimeConnectionState, string?>? StateChanged;
    public event Action<long, string, MessagingEventEnvelope>? EventReceived;

    public async ValueTask ConnectAsync(
        MessagingProfileIdentity profile,
        long profileEpoch,
        Func<CancellationToken, ValueTask<string>> accessTokenProvider,
        string? initialCursor = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(accessTokenProvider);

        if (!_profileManager.IsCurrentEpoch(profileEpoch, profile.ProfileId))
        {
            return;
        }

        await CancelAndAwaitCurrentGenerationAsync().ConfigureAwait(false);

        long generation;
        CancellationTokenSource cts;
        lock (_gate)
        {
            generation = Interlocked.Increment(ref _socketGeneration);
            _boundEpoch = profileEpoch;
            _boundProfileId = profile.ProfileId;
            _currentCursor = initialCursor;
            _seenEventIds.Clear();
            _seenEventOrder.Clear();
            cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            _generationCts = cts;
        }

        SetStateIfCurrent(generation, profileEpoch, profile.ProfileId, MessagingRealtimeConnectionState.Connecting, null);

        var pump = RunConnectionLoopAsync(profile, profileEpoch, generation, accessTokenProvider, cts.Token);
        lock (_gate)
        {
            _pumpTask = pump;
        }
    }

    public async ValueTask DisconnectAsync(CancellationToken cancellationToken = default)
    {
        var epoch = _boundEpoch;
        var profileId = _boundProfileId;
        await CancelAndAwaitCurrentGenerationAsync().ConfigureAwait(false);

        lock (_gate)
        {
            _state = MessagingRealtimeConnectionState.Disconnected;
            _statusMessage = null;
        }

        if (profileId is not null)
        {
            StateChanged?.Invoke(epoch, profileId, MessagingRealtimeConnectionState.Disconnected, null);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await CancelAndAwaitCurrentGenerationAsync().ConfigureAwait(false);
        lock (_gate)
        {
            _seenEventIds.Clear();
            _seenEventOrder.Clear();
            _state = MessagingRealtimeConnectionState.Disconnected;
            _statusMessage = null;
        }
    }

    private async Task RunConnectionLoopAsync(
        MessagingProfileIdentity profile,
        long profileEpoch,
        long generation,
        Func<CancellationToken, ValueTask<string>> accessTokenProvider,
        CancellationToken ct)
    {
        var reconnectAttempt = 0;

        while (!ct.IsCancellationRequested && IsActiveGeneration(generation, profileEpoch, profile.ProfileId))
        {
            IMessagingRealtimeSocket? socket = null;
            try
            {
                if (reconnectAttempt > 0)
                {
                    SetStateIfCurrent(generation, profileEpoch, profile.ProfileId, MessagingRealtimeConnectionState.Reconnecting, null);
                }

                // Always acquire a fresh access token and a fresh single-use ticket on every connect/reconnect.
                var accessToken = await accessTokenProvider(ct).ConfigureAwait(false);
                if (!IsActiveGeneration(generation, profileEpoch, profile.ProfileId))
                {
                    return;
                }

                var ticket = await _messagingClient.IssueRealtimeTicketAsync(profile, accessToken, ct).ConfigureAwait(false);
                if (!IsActiveGeneration(generation, profileEpoch, profile.ProfileId))
                {
                    return;
                }

                var wsUri = BuildRealtimeWebSocketUri(profile.BaseGatewayUrl, ticket.Ticket);
                socket = _options.SocketFactory is not null
                    ? _options.SocketFactory()
                    : new ClientWebSocketAdapter();

                await socket.ConnectAsync(wsUri, SubProtocol, ct).ConfigureAwait(false);
                if (!IsActiveGeneration(generation, profileEpoch, profile.ProfileId))
                {
                    await SafeCloseSocketAsync(socket, "stale_generation").ConfigureAwait(false);
                    return;
                }

                reconnectAttempt = 0;
                SetStateIfCurrent(generation, profileEpoch, profile.ProfileId, MessagingRealtimeConnectionState.Connected, null);

                // Hydrate missed events monotonically from durable cursor before/alongside live frames.
                await CatchUpFromCursorAsync(profile, profileEpoch, generation, accessToken, ct).ConfigureAwait(false);

                var terminalRevoked = await ReceiveLoopAsync(socket, profileEpoch, profile.ProfileId, generation, ct).ConfigureAwait(false);
                if (terminalRevoked || _state == MessagingRealtimeConnectionState.Revoked)
                {
                    SetStateIfCurrent(
                        generation,
                        profileEpoch,
                        profile.ProfileId,
                        MessagingRealtimeConnectionState.Revoked,
                        "This device was revoked. Re-pair from desktop to reconnect.");
                    return;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (MessagingDomainException ex) when (IsTerminalRevocationError(ex))
            {
                SetStateIfCurrent(
                    generation,
                    profileEpoch,
                    profile.ProfileId,
                    MessagingRealtimeConnectionState.Revoked,
                    ex.Message);
                return;
            }
            catch (Exception ex)
            {
                if (!IsActiveGeneration(generation, profileEpoch, profile.ProfileId))
                {
                    return;
                }
                SetStateIfCurrent(generation, profileEpoch, profile.ProfileId, MessagingRealtimeConnectionState.Error, ex.Message);
            }
            finally
            {
                if (socket is not null)
                {
                    await socket.DisposeAsync().ConfigureAwait(false);
                }
            }

            if (ct.IsCancellationRequested || !IsActiveGeneration(generation, profileEpoch, profile.ProfileId))
            {
                return;
            }

            var delay = ComputeBackoffDelay(reconnectAttempt++);
            SetStateIfCurrent(generation, profileEpoch, profile.ProfileId, MessagingRealtimeConnectionState.Reconnecting, null);
            try
            {
                await Task.Delay(delay, _timeProvider, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
        }
    }

    private async Task CatchUpFromCursorAsync(
        MessagingProfileIdentity profile,
        long profileEpoch,
        long generation,
        string accessToken,
        CancellationToken ct)
    {
        var maxPages = Math.Clamp(_options.MaxReplayPagesPerCatchUp, 1, 100);
        var pageSize = Math.Clamp(_options.ReplayPageSize, 1, 500);
        var hasMore = true;

        for (var pageIndex = 0; pageIndex < maxPages && hasMore && !ct.IsCancellationRequested; pageIndex++)
        {
            if (!IsActiveGeneration(generation, profileEpoch, profile.ProfileId))
            {
                return;
            }

            var previousCursor = _currentCursor;
            var page = await _messagingClient.ReplayEventsAsync(profile, accessToken, previousCursor, pageSize, ct).ConfigureAwait(false);
            if (!IsActiveGeneration(generation, profileEpoch, profile.ProfileId))
            {
                return;
            }

            if (page.HasMore && (page.Events.Count == 0 || string.IsNullOrWhiteSpace(page.NextCursor) ||
                string.Equals(page.NextCursor, previousCursor, StringComparison.Ordinal)))
                throw new InvalidDataException("Messaging replay did not advance its cursor.");

            foreach (var ev in page.Events)
            {
                TryApplyEnvelope(generation, profileEpoch, profile.ProfileId, ev);
            }

            if (!string.IsNullOrWhiteSpace(page.NextCursor))
            {
                _currentCursor = page.NextCursor;
            }

            hasMore = page.HasMore;
        }
        if (hasMore && !ct.IsCancellationRequested && IsActiveGeneration(generation, profileEpoch, profile.ProfileId))
            throw new InvalidOperationException("Messaging replay requires another catch-up pass.");
    }

    private async Task<bool> ReceiveLoopAsync(
        IMessagingRealtimeSocket socket,
        long profileEpoch,
        string profileId,
        long generation,
        CancellationToken ct)
    {
        var buffer = new byte[MaxInboundFrameBytes];
        using var frame = new MemoryStream();

        while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested && IsActiveGeneration(generation, profileEpoch, profileId))
        {
            frame.SetLength(0);
            ValueWebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return IsTerminalRevocationClose(socket.CloseStatus, socket.CloseStatusDescription);
                }

                if (frame.Length + result.Count > MaxInboundFrameBytes)
                {
                    await SafeCloseSocketAsync(socket, "frame_too_large").ConfigureAwait(false);
                    return false;
                }

                if (result.Count > 0)
                {
                    frame.Write(buffer, 0, result.Count);
                }
            }
            while (!result.EndOfMessage);

            if (result.MessageType != WebSocketMessageType.Text || frame.Length == 0)
            {
                continue;
            }

            if (!IsActiveGeneration(generation, profileEpoch, profileId))
            {
                return false;
            }

            try
            {
                var json = Encoding.UTF8.GetString(frame.GetBuffer(), 0, (int)frame.Length);
                var envelope = JsonSerializer.Deserialize<MessagingEventEnvelope>(json, JsonOptions);
                if (envelope is not null && !string.IsNullOrWhiteSpace(envelope.EventId))
                {
                    TryApplyEnvelope(generation, profileEpoch, profileId, envelope);
                    if (string.Equals(envelope.Type, MessagingEventTypes.DeviceRevoked, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
            catch (JsonException)
            {
                // Ignore malformed or heartbeat frames without breaking the realtime stream.
            }
        }

        return IsTerminalRevocationClose(socket.CloseStatus, socket.CloseStatusDescription);
    }

    private bool TryApplyEnvelope(long generation, long profileEpoch, string profileId, MessagingEventEnvelope envelope)
    {
        if (!IsActiveGeneration(generation, profileEpoch, profileId))
        {
            return false;
        }

        var maxSeen = Math.Max(16, _options.MaxSeenEventIds);
        lock (_gate)
        {
            if (!_seenEventIds.Add(envelope.EventId))
            {
                return false;
            }

            _seenEventOrder.Enqueue(envelope.EventId);
            while (_seenEventOrder.Count > maxSeen)
            {
                var oldest = _seenEventOrder.Dequeue();
                _seenEventIds.Remove(oldest);
            }

            if (!string.IsNullOrWhiteSpace(envelope.Cursor))
            {
                _currentCursor = envelope.Cursor;
            }
        }

        if (string.Equals(envelope.Type, MessagingEventTypes.DeviceRevoked, StringComparison.Ordinal))
        {
            SetStateIfCurrent(
                generation,
                profileEpoch,
                profileId,
                MessagingRealtimeConnectionState.Revoked,
                "This device was revoked. Re-pair from desktop to reconnect.");
        }

        EventReceived?.Invoke(profileEpoch, profileId, envelope);
        return true;
    }

    private bool IsActiveGeneration(long generation, long profileEpoch, string profileId) =>
        !_disposed
        && Interlocked.Read(ref _socketGeneration) == generation
        && _boundEpoch == profileEpoch
        && string.Equals(_boundProfileId, profileId, StringComparison.Ordinal)
        && _profileManager.IsCurrentEpoch(profileEpoch, profileId);

    private void SetStateIfCurrent(
        long generation,
        long profileEpoch,
        string profileId,
        MessagingRealtimeConnectionState nextState,
        string? message)
    {
        bool changed;
        lock (_gate)
        {
            if (!IsActiveGeneration(generation, profileEpoch, profileId))
            {
                return;
            }

            changed = _state != nextState || !string.Equals(_statusMessage, message, StringComparison.Ordinal);
            _state = nextState;
            _statusMessage = message;
        }

        if (changed)
        {
            StateChanged?.Invoke(profileEpoch, profileId, nextState, message);
        }
    }

    private async Task CancelAndAwaitCurrentGenerationAsync()
    {
        CancellationTokenSource? cts;
        Task? pump;
        lock (_gate)
        {
            Interlocked.Increment(ref _socketGeneration);
            cts = _generationCts;
            _generationCts = null;
            pump = _pumpTask;
            _pumpTask = null;
        }

        if (cts is not null)
        {
            try
            { await cts.CancelAsync().ConfigureAwait(false); }
            catch (ObjectDisposedException) { }
            cts.Dispose();
        }

        if (pump is not null)
        {
            try
            { await pump.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
    }

    private TimeSpan ComputeBackoffDelay(int attempt)
    {
        var baseMs = Math.Max(50, _options.BaseReconnectDelay.TotalMilliseconds);
        var maxMs = Math.Max(baseMs, _options.MaxReconnectDelay.TotalMilliseconds);
        var expMs = Math.Min(maxMs, baseMs * Math.Pow(2, Math.Min(attempt, 8)));
        var jitterMs = Random.Shared.NextDouble() * Math.Max(25, expMs * 0.2);
        return TimeSpan.FromMilliseconds(expMs + jitterMs);
    }

    internal static Uri BuildRealtimeWebSocketUri(Uri baseGatewayUrl, string ticket)
    {
        var builder = new UriBuilder(baseGatewayUrl)
        {
            Scheme = string.Equals(baseGatewayUrl.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                ? "ws"
                : "wss"
        };
        var basePath = builder.Path.TrimEnd('/');
        builder.Path = $"{basePath}/openconnect/v1/messaging/realtime";
        builder.Query = $"ticket={Uri.EscapeDataString(ticket)}";
        return builder.Uri;
    }

    internal static bool IsTerminalRevocationClose(WebSocketCloseStatus? status, string? description)
    {
        if (status is null)
        {
            return false;
        }

        var code = (int)status.Value;
        if (code is 4401 or 4403)
        {
            return true;
        }

        if (status.Value == WebSocketCloseStatus.PolicyViolation &&
            !string.IsNullOrWhiteSpace(description) &&
            description.Contains("revoked", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool IsTerminalRevocationError(MessagingDomainException ex) =>
        ex.StatusCode is 401 or 403
        && (string.Equals(ex.ErrorCode, "device_revoked", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ex.ErrorCode, "refresh_token_reuse_detected", StringComparison.OrdinalIgnoreCase)
            || string.Equals(ex.ErrorCode, "unauthorized", StringComparison.OrdinalIgnoreCase));

    private static async Task SafeCloseSocketAsync(IMessagingRealtimeSocket socket, string reason)
    {
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, reason, cts.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // Best-effort teardown.
        }
    }

    private sealed class ClientWebSocketAdapter : IMessagingRealtimeSocket
    {
        private readonly ClientWebSocket _ws = new();

        public WebSocketState State => _ws.State;
        public WebSocketCloseStatus? CloseStatus => _ws.CloseStatus;
        public string? CloseStatusDescription => _ws.CloseStatusDescription;

        public async ValueTask ConnectAsync(Uri uri, string subProtocol, CancellationToken cancellationToken)
        {
            _ws.Options.AddSubProtocol(subProtocol);
            await _ws.ConnectAsync(uri, cancellationToken).ConfigureAwait(false);
        }

        public ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken) =>
            _ws.ReceiveAsync(buffer, cancellationToken);

        public async ValueTask CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            await _ws.CloseAsync(closeStatus, statusDescription, cancellationToken).ConfigureAwait(false);

        public ValueTask DisposeAsync()
        {
            _ws.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
