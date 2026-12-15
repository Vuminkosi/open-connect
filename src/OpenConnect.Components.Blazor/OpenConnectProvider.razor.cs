using System.Net.WebSockets;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Abstractions;
using OpenConnect.Client;
using OpenConnect.Components.Contracts;

namespace OpenConnect.Components.Blazor;

/// <summary>
/// Cascades the shared <see cref="ComposerSession"/> (client state, session id,
/// event stream cursor) and the <see cref="OpenConnectComponentRegistry"/>
/// (component catalogue) to descendant components such as <see cref="MiniComposer"/>
/// and <see cref="OpenConnectNavigatorProvider"/>.
/// Consumes <see cref="IOpenConnectClient"/> over HTTP; never uses NATS in the browser.
/// </summary>
public partial class OpenConnectProvider : ComponentBase, IAsyncDisposable
{
    private CancellationTokenSource? _loopCts;
    private string? _subscribedSessionId;
    private string? _invalidSessionId;
    private bool _disposed;

    [Inject] private IOpenConnectClient Client { get; set; } = default!;

    [Inject] private OpenConnectComponentRegistry Registry { get; set; } = default!;

    [Inject] private ComposerSession Session { get; set; } = default!;

    [Inject] private IServiceProvider ServiceProvider { get; set; } = default!;

    [Inject]
    private IEnumerable<IConfigureOpenConnectComponent> ComponentConfigurations { get; set; }
        = Enumerable.Empty<IConfigureOpenConnectComponent>();

    [CascadingParameter(Name = "OpenConnectProvider")]
    private OpenConnectProvider? ParentProvider { get; set; }

    /// <summary>Gateway session whose events are streamed. Required.</summary>
    [Parameter] public string? SessionId { get; set; }

    /// <summary>When true (default), the provider polls the event snapshot endpoint.</summary>
    [Parameter] public bool AutoSubscribe { get; set; } = true;

    /// <summary>Delay between snapshot polls. Defaults to 2 seconds.</summary>
    [Parameter] public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(2);

    [Parameter] public RenderFragment? ChildContent { get; set; }

    protected override void OnInitialized()
    {
        if (ParentProvider is not null && !ReferenceEquals(ParentProvider, this))
        {
            throw new InvalidOperationException("Nested OpenConnectProvider instances are not permitted. Use a single root OpenConnectProvider.");
        }

        foreach (var configuration in ComponentConfigurations)
        {
            configuration.Apply(Registry);
        }

        Session.Changed += OnSessionChanged;
    }

    protected override void OnParametersSet()
    {
        var sessionId = SessionId?.Trim();
        if (!string.IsNullOrEmpty(sessionId))
        {
            if (!TryParseSessionId(sessionId, out _))
            {
                MarkInvalidSession(sessionId);
                return;
            }

            _invalidSessionId = null;
            if (!string.Equals(sessionId, Session.SessionId, StringComparison.Ordinal))
            {
                Session.AttachSession(sessionId);
            }
        }

        if (AutoSubscribe && !string.IsNullOrEmpty(Session.SessionId))
        {
            RestartLoop(Session.SessionId!);
        }
        else if (!AutoSubscribe)
        {
            StopLoop();
        }
    }

    /// <summary>Forces a reconnect of the event stream (used by the composer's retry action).</summary>
    public void Reconnect()
    {
        var sessionId = Session.SessionId;
        if (!string.IsNullOrEmpty(sessionId))
        {
            RestartLoop(sessionId!, force: true);
        }
    }

    private void RestartLoop(string sessionId, bool force = false)
    {
        if (!TryParseSessionId(sessionId, out var parsedSessionId))
        {
            MarkInvalidSession(sessionId, force);
            return;
        }

        _invalidSessionId = null;
        if (!force && string.Equals(_subscribedSessionId, sessionId, StringComparison.Ordinal) && _loopCts is not null)
        {
            return;
        }

        StopLoop();
        _subscribedSessionId = sessionId;
        _loopCts = new CancellationTokenSource();
        _ = RunLoopAsync(parsedSessionId, _loopCts.Token);
    }

    private void MarkInvalidSession(string sessionId, bool force = false)
    {
        StopLoop();
        if (!force && string.Equals(_invalidSessionId, sessionId, StringComparison.Ordinal) &&
            Session.Connection == ComposerConnectionState.Error)
        {
            return;
        }

        _invalidSessionId = sessionId;
        Session.MarkError("Invalid session identifier. Expected a valid ULID.");
    }

    private void StopLoop()
    {
        _subscribedSessionId = null;
        try
        {
            _loopCts?.Cancel();
        }
        catch (ObjectDisposedException) { }

        _loopCts?.Dispose();
        _loopCts = null;
    }

    private async Task RunLoopAsync(SessionId sessionId, CancellationToken token)
    {
        var clientOptions = ServiceProvider.GetService<OpenConnectClientOptions>();
        var reconnectEnabled = clientOptions?.Reconnect.Enabled ?? true;
        var resumeFromLastCursor = clientOptions?.Reconnect.ResumeFromLastCursor ?? true;
        var initialDelay = clientOptions?.Reconnect.InitialDelay ?? TimeSpan.FromSeconds(2);
        var maxDelay = clientOptions?.Reconnect.MaxDelay ?? TimeSpan.FromSeconds(30);
        var timeProvider = ServiceProvider.GetService<TimeProvider>() ?? TimeProvider.System;

        Session.MarkConnecting();
        var failures = 0;
        var webSocketUnavailable = false;
        string? activeConnectionId = null;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var cursor = resumeFromLastCursor ? Session.LastSequence : 0;
                    if (Client is IRealtimeOpenConnectClient realtimeClient && !webSocketUnavailable)
                    {
                        try
                        {
                            await foreach (var record in realtimeClient.SubscribeEventsWebSocketAsync(sessionId, cursor, token).ConfigureAwait(false))
                            {
                                if (record.Type.Equals("registered", StringComparison.OrdinalIgnoreCase))
                                {
                                    using var registration = System.Text.Json.JsonDocument.Parse(record.Data);
                                    var root = registration.RootElement;
                                    var connectionId = root.TryGetProperty("connectionId", out var connection) ? connection.GetString() : null;
                                    var registeredSession = root.TryGetProperty("sessionId", out var registered) ? registered.GetString() : null;
                                    if (!Session.RegisterConnection(connectionId ?? string.Empty, registeredSession ?? string.Empty))
                                        throw new WebSocketException("The event socket registration did not match the active session.");
                                    activeConnectionId = connectionId;
                                    Session.MarkIdle();
                                    continue;
                                }

                                if (activeConnectionId is not null)
                                    Session.ApplyConnectionEvent(record, activeConnectionId);
                            }

                            Session.DisconnectConnection(activeConnectionId);
                            activeConnectionId = null;
                            failures = 0;
                            await InvokeAsync(StateHasChanged);
                            await Task.Delay(PollInterval, timeProvider, token).ConfigureAwait(false);
                            continue;
                        }
                        catch (Exception ex) when (ex is WebSocketException or OpenConnectWebSocketClosedException)
                        {
                            // A socket that had registered can reconnect after a transient drop.
                            // An endpoint that never registered falls back to HTTP snapshots.
                            webSocketUnavailable = activeConnectionId is null;
                            Session.DisconnectConnection(activeConnectionId);
                            activeConnectionId = null;
                        }
                    }

                    var receivedEvent = false;
                    await foreach (var record in Client.SubscribeEventsAsync(sessionId, Session.LastSequence, token).ConfigureAwait(false))
                    {
                        receivedEvent = true;
                        // HTTP snapshots remain useful for ordinary conversation state, but
                        // cannot establish a connection identity or authorize LiveUI actions.
                        if (!record.Type.Equals(ClientInteractionEventTypes.Request, StringComparison.Ordinal) &&
                            !record.Type.Equals(ClientInteractionEventTypes.Cancellation, StringComparison.Ordinal))
                            Session.ApplyEvent(record);
                    }

                    if (!receivedEvent)
                    {
                        Session.MarkIdle();
                    }

                    failures = 0;
                    await InvokeAsync(StateHasChanged);
                    await Task.Delay(PollInterval, timeProvider, token).ConfigureAwait(false);
                }
                catch (OpenConnectClientException ex) when (ex.StatusCodeValue == 404 && !token.IsCancellationRequested)
                {
                    // Session is brand new and has not had any events/tasks created yet on the gateway.
                    // Keep session active in Idle/Ready state so user can immediately type and send messages.
                    Session.MarkIdle();
                    failures = 0;
                    await InvokeAsync(StateHasChanged);
                    await Task.Delay(PollInterval, timeProvider, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    Session.DisconnectConnection(activeConnectionId);
                    break;
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    Session.DisconnectConnection(activeConnectionId);
                    activeConnectionId = null;
                    failures++;
                    if (!reconnectEnabled)
                    {
                        Session.MarkError("Connection interrupted and automatic reconnect is disabled.");
                        await InvokeAsync(StateHasChanged);
                        break;
                    }

                    Session.MarkReconnecting(failures == 1
                        ? "Connection interrupted. Retrying…"
                        : $"Connection interrupted (attempt {failures}). Retrying…");
                    await InvokeAsync(StateHasChanged);
                    var backoff = ComputeReconnectDelay(failures, initialDelay, maxDelay);
                    try
                    {
                        await Task.Delay(backoff, timeProvider, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    _ = ex;
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    internal static TimeSpan ComputeReconnectDelay(int failures, TimeSpan initialDelay, TimeSpan maxDelay)
    {
        var effectiveInitial = initialDelay > TimeSpan.Zero ? initialDelay : TimeSpan.FromSeconds(2);
        var effectiveMax = maxDelay >= effectiveInitial ? maxDelay : effectiveInitial;
        if (failures <= 1)
        {
            return effectiveInitial;
        }

        var shift = Math.Min(failures - 1, 30);
        var multiplier = 1L << shift;
        if (effectiveInitial.Ticks > effectiveMax.Ticks / multiplier)
        {
            return effectiveMax;
        }

        return TimeSpan.FromTicks(effectiveInitial.Ticks * multiplier);
    }

    private void OnSessionChanged()
    {
        var sessionId = Session.SessionId;
        if (AutoSubscribe && !string.IsNullOrWhiteSpace(sessionId))
        {
            RestartLoop(sessionId!);
        }

        _ = InvokeAsync(StateHasChanged);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Session.Changed -= OnSessionChanged;
        StopLoop();
        Session.DisposeVoiceState();
        try
        {
            ServiceProvider?.GetService<IVoiceClientService>()?.InvalidateAllEpochs();
        }
        catch (ObjectDisposedException)
        {
            // Service provider engine scope can already be disposed during circuit teardown.
        }
        await Task.CompletedTask;
        GC.SuppressFinalize(this);
    }

    private static bool TryParseSessionId(string sessionIdValue, out SessionId sessionId)
    {
        try
        {
            sessionId = new SessionId(Ulid.Parse(sessionIdValue));
            return true;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            sessionId = default;
            return false;
        }
    }
}
