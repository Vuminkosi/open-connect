using System.IO.Pipelines;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Speech;
using OpenConnect.Core.Configuration;
using OpenConnect.Hosting.AspNetCore.Execution;
using OpenConnect.Hosting.AspNetCore.Streaming;
using OpenConnect.Hosting.AspNetCore.Voice;

namespace OpenConnect.Hosting.AspNetCore;

internal sealed class VoiceRealtimeTimeouts
{
    public static readonly VoiceRealtimeTimeouts Default = new();

    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan MaxSessionDuration { get; init; } = TimeSpan.FromMinutes(15);
}

internal sealed class BoundedTurnDedupeStore
{
    public const int DefaultMaxEntries = 4096;
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(15);

    private readonly int _maxEntries;
    private readonly TimeSpan _ttl;
    private readonly object _gate = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, DateTimeOffset ExpiresAt)>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, DateTimeOffset ExpiresAt)> _order = new();

    public BoundedTurnDedupeStore(int maxEntries = DefaultMaxEntries, TimeSpan? ttl = null)
    {
        if (maxEntries <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "Maximum dedupe entries must be positive.");
        var effectiveTtl = ttl ?? DefaultTtl;
        if (effectiveTtl <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(ttl), "Dedupe TTL must be positive.");
        _maxEntries = maxEntries;
        _ttl = effectiveTtl;
    }

    public int MaxEntries => _maxEntries;

    public int Count
    {
        get
        {
            lock (_gate)
                return _entries.Count;
        }
    }

    public bool TryContains(string key, DateTimeOffset now)
    {
        lock (_gate)
        {
            PruneExpiredLocked(now);
            if (!_entries.TryGetValue(key, out var node))
                return false;
            if (node.Value.ExpiresAt <= now)
            {
                _order.Remove(node);
                _entries.Remove(key);
                return false;
            }
            return true;
        }
    }

    public void Record(string key, DateTimeOffset now)
    {
        lock (_gate)
        {
            PruneExpiredLocked(now);
            if (_entries.TryGetValue(key, out var existing))
            {
                _order.Remove(existing);
                _entries.Remove(key);
            }
            while (_entries.Count >= _maxEntries && _order.First is { } oldest)
            {
                _order.RemoveFirst();
                _entries.Remove(oldest.Value.Key);
            }
            var node = _order.AddLast((key, now.Add(_ttl)));
            _entries[key] = node;
        }
    }

    private void PruneExpiredLocked(DateTimeOffset now)
    {
        while (_order.First is { } oldest && oldest.Value.ExpiresAt <= now)
        {
            _order.RemoveFirst();
            _entries.Remove(oldest.Value.Key);
        }
    }
}

internal static class VoiceRealtimeWebSocketHandler
{
    private const int MaxHandshakeBytes = 4096;
    private const int MaxFrameBytes = 96 * 1024;
    private const long MaxPcmBytes = 32 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly BoundedTurnDedupeStore DefaultTurnDedupeStore = new();

    public static async Task HandleAsync(HttpContext context, string sessionId, CancellationToken cancellationToken)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var wsOptions = context.RequestServices.GetService<IOptions<SessionWebSocketOptions>>()?.Value
            ?? new SessionWebSocketOptions();
        if (!SessionWebSocketHandler.IsOriginAllowed(context, wsOptions, out var originFailure))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            if (!string.IsNullOrEmpty(originFailure))
                await context.Response.WriteAsync(originFailure, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!TryIdentity(context, out var tenant, out var principal) || !UlidTryParse(sessionId, out var sessionValue))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var sessions = context.RequestServices.GetService<InMemorySessionStore>();
        var session = sessions?.Get(sessionValue);
        if (session is null || session.TenantId.Value != tenant || session.PrincipalId.Value != principal)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var requestedProtocols = context.WebSockets.WebSocketRequestedProtocols;
        var requestsV2 = requestedProtocols.Contains(VoiceDuplexSessionHandler.SubProtocol, StringComparer.Ordinal);
        var requestsV1 = requestedProtocols.Contains("openconnect.voice.v1", StringComparer.Ordinal);
        if (requestsV2)
        {
            var voiceOptions = context.RequestServices.GetService<IOptions<OpenConnectVoiceOptions>>()?.Value
                ?? new OpenConnectVoiceOptions();
            if (voiceOptions.EnableContinuousConversation)
            {
                using var duplexBrowser = await context.WebSockets.AcceptWebSocketAsync(VoiceDuplexSessionHandler.SubProtocol).ConfigureAwait(false);
                await VoiceDuplexSessionHandler.HandleSocketAsync(duplexBrowser, context, sessionId, tenant, principal, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (!requestsV1)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
        }

        using var browser = await context.WebSockets.AcceptWebSocketAsync("openconnect.voice.v1").ConfigureAwait(false);
        var egressDecision = VoiceAudioEgressPolicy.Evaluate(context.RequestServices, new TenantId(tenant));
        if (!egressDecision.LiveTranscriptionAllowed)
        {
            await CloseAsync(browser, WebSocketCloseStatus.PolicyViolation, egressDecision.ErrorCode ?? ErrorCodes.CapabilityUnavailable, cancellationToken).ConfigureAwait(false);
            return;
        }

        var localOnly = !egressDecision.ExternalAudioAllowed;
        var realtimeSpeechToText = context.RequestServices.GetService<IRealtimeSpeechToTextClient>();
        if (!localOnly && realtimeSpeechToText is { IsConfigured: true })
        {
            await HandleSdkSpeechToTextAsync(browser, realtimeSpeechToText, context, sessionId, tenant, principal, cancellationToken).ConfigureAwait(false);
            return;
        }

        var configuration = context.RequestServices.GetService<IConfiguration>();
        var workerToken = configuration?["OPENCONNECT_WORKER_TOKEN"];
        var workerEndpoint = configuration?["Workers:Transcription:Endpoint"];
        if (string.IsNullOrWhiteSpace(workerToken) || !TryCreateWorkerUri(workerEndpoint,
                localOnly, out var realtimeUri))
        {
            var closeReason = localOnly && !string.IsNullOrWhiteSpace(egressDecision.ErrorCode)
                ? egressDecision.ErrorCode!
                : "voice_unavailable";
            await CloseAsync(browser, WebSocketCloseStatus.PolicyViolation, closeReason, cancellationToken).ConfigureAwait(false);
            return;
        }

        var timeouts = context.RequestServices.GetService<VoiceRealtimeTimeouts>() ?? VoiceRealtimeTimeouts.Default;
        var timeProvider = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;

        // Read and validate the browser handshake with a bounded timeout before opening any upstream worker connection.
        var (handshakeOk, captureId, speechEpoch, connectionId) = await ReceiveAndValidateHandshakeAsync(
            browser, sessionId, timeouts.HandshakeTimeout, timeProvider, cancellationToken).ConfigureAwait(false);
        if (!handshakeOk)
            return;

        using var upstream = new ClientWebSocket();
        upstream.Options.SetRequestHeader("Authorization", $"Bearer {workerToken}");
        try
        {
            using var tls = WorkerWebSocketTls.Configure(upstream, realtimeUri!, configuration);
            using var connectTimeout = new TimeoutScope(timeouts.HandshakeTimeout, timeProvider, cancellationToken);
            await upstream.ConnectAsync(realtimeUri!, connectTimeout.Token).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            await CloseAsync(browser, WebSocketCloseStatus.EndpointUnavailable, "transcription_unavailable", cancellationToken).ConfigureAwait(false);
            return;
        }

        // The worker emits the provider session acknowledgement before it starts
        // consuming audio. Wait for that boundary (with a timeout) so queued browser PCM cannot
        // reach Meta before the provider handshake is complete.
        var workerHandshake = await ReceiveWorkerMessageAsync(upstream, timeouts.HandshakeTimeout, timeProvider, cancellationToken).ConfigureAwait(false);
        if (workerHandshake is null)
        {
            await CloseAsync(browser, WebSocketCloseStatus.EndpointUnavailable, "transcription_unavailable", cancellationToken).ConfigureAwait(false);
            return;
        }
        await browser.SendAsync(workerHandshake.Value.Payload, workerHandshake.Value.MessageType, true, cancellationToken).ConfigureAwait(false);

        // The worker owns the provider handshake and credentials. The browser handshake is
        // host-owned metadata only and must never be forwarded to Meta.
        var logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("OpenConnect.VoiceRealtime")
            ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        using var sessionLifetime = new TimeoutScope(timeouts.MaxSessionDuration, timeProvider, cancellationToken);
        using var relayCancellation = CancellationTokenSource.CreateLinkedTokenSource(sessionLifetime.Token, context.RequestAborted);
        var browserToWorker = RelayBrowserToWorkerAsync(browser, upstream, captureId, speechEpoch, timeouts.IdleTimeout, timeProvider, relayCancellation.Token);
        var workerToBrowser = RelayWorkerToBrowserAsync(upstream, browser, context, sessionId, captureId, speechEpoch, tenant, principal, relayCancellation.Token, logger, connectionId);
        await Task.WhenAny(browserToWorker, workerToBrowser).ConfigureAwait(false);
        relayCancellation.Cancel();
        try
        { await Task.WhenAll(browserToWorker, workerToBrowser).ConfigureAwait(false); }
        catch (OperationCanceledException) when (relayCancellation.IsCancellationRequested) { }
        catch (Exception exception) { logger.LogWarning("Realtime voice relay stopped with {ExceptionType}.", exception.GetType().Name); }
    }

    internal static async Task HandleSdkSpeechToTextAsync(
        WebSocket browser,
        IRealtimeSpeechToTextClient realtimeSpeechToText,
        HttpContext context,
        string sessionId,
        Ulid tenant,
        Ulid principal,
        CancellationToken cancellationToken)
    {
        var timeouts = context.RequestServices.GetService<VoiceRealtimeTimeouts>() ?? VoiceRealtimeTimeouts.Default;
        var timeProvider = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;

        var (handshakeOk, captureId, speechEpoch, connectionId) = await ReceiveAndValidateHandshakeAsync(
            browser, sessionId, timeouts.HandshakeTimeout, timeProvider, cancellationToken).ConfigureAwait(false);
        if (!handshakeOk)
            return;

        await SendJsonAsync(browser, new { type = "session", sessionId, source = "sdk-stt" }, cancellationToken).ConfigureAwait(false);

        var logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("OpenConnect.VoiceRealtime")
            ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        var vadDetector = context.RequestServices.GetService<IVoiceActivityDetector>();
        using var vadStream = vadDetector is not null ? new SileroVoiceActivityAudioStream(vadDetector) : null;
        using var sessionLifetime = new TimeoutScope(timeouts.MaxSessionDuration, timeProvider, cancellationToken);
        using var relayCancellation = CancellationTokenSource.CreateLinkedTokenSource(sessionLifetime.Token, context.RequestAborted);
        using var sendGate = new SemaphoreSlim(1, 1);
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 256 * 1024, resumeWriterThreshold: 128 * 1024));

        var pumpTask = PumpBrowserToPipeAsync(browser, pipe.Writer, vadStream, timeouts.IdleTimeout, timeProvider, logger, relayCancellation.Token);
        var transcribeTask = TranscribeViaSdkAsync(
            pipe.Reader.AsStream(),
            realtimeSpeechToText,
            browser,
            sendGate,
            context,
            sessionId,
            captureId,
            speechEpoch,
            tenant,
            principal,
            connectionId,
            logger,
            relayCancellation.Token);

        var first = await Task.WhenAny(pumpTask, transcribeTask).ConfigureAwait(false);
        if (first == transcribeTask || pumpTask.IsFaulted)
        {
            await relayCancellation.CancelAsync().ConfigureAwait(false);
        }

        try
        {
            await Task.WhenAll(pumpTask, transcribeTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (relayCancellation.IsCancellationRequested) { }
        catch (Exception exception)
        {
            logger.LogWarning("Realtime SDK speech-to-text stopped with {ExceptionType}.", exception.GetType().Name);
        }
    }

    private static async Task PumpBrowserToPipeAsync(
        WebSocket browser,
        PipeWriter writer,
        SileroVoiceActivityAudioStream? vadStream,
        TimeSpan idleTimeout,
        TimeProvider timeProvider,
        ILogger logger,
        CancellationToken token)
    {
        var buffer = new byte[MaxFrameBytes];
        long total = 0;
        var vadActive = vadStream is not null;
        var speechDetected = false;
        try
        {
            while (browser.State == WebSocketState.Open && !token.IsCancellationRequested)
            {
                WebSocketReceiveResult result;
                using (var idleScope = new TimeoutScope(idleTimeout, timeProvider, token))
                {
                    try
                    {
                        result = await browser.ReceiveAsync(buffer, idleScope.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested && idleScope.IsCancellationRequested)
                    {
                        await CloseAsync(browser, WebSocketCloseStatus.PolicyViolation, "idle_timeout", CancellationToken.None).ConfigureAwait(false);
                        break;
                    }
                }
                if (result.MessageType == WebSocketMessageType.Close)
                    break;
                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    if (result.Count == 0 || result.Count > MaxFrameBytes || (result.Count & 1) != 0 || (total += result.Count) > MaxPcmBytes)
                        throw new InvalidDataException("PCM16 frame is invalid or exceeds the capture limit.");

                    if (vadActive && vadStream is not null)
                    {
                        try
                        {
                            var activities = await vadStream.AppendPcm16Async(buffer.AsMemory(0, result.Count), 24_000, token).ConfigureAwait(false);
                            foreach (var activity in activities)
                            {
                                if (activity.IsSpeech && !speechDetected)
                                {
                                    speechDetected = true;
                                    logger.LogInformation("Gateway Silero VAD detected speech activity at frame {FrameSequence} (probability {Probability:F2}).",
                                        activity.Sequence, activity.SpeechProbability);
                                }
                            }
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            vadActive = false;
                            logger.LogWarning("Gateway Silero VAD processing failed ({ExceptionType}); continuing realtime audio stream.", ex.GetType().Name);
                        }
                    }

                    var flush = await writer.WriteAsync(buffer.AsMemory(0, result.Count), token).ConfigureAwait(false);
                    if (flush.IsCompleted || flush.IsCanceled)
                        break;
                }
                else if (result.MessageType == WebSocketMessageType.Text)
                {
                    var text = await CompleteTextMessageAsync(browser, buffer, result, MaxHandshakeBytes, idleTimeout, timeProvider, token).ConfigureAwait(false);
                    if (text is null)
                        break;
                    if (IsEndStreamControl(text))
                        break;
                }
            }
        }
        finally
        {
            Array.Clear(buffer);
            await writer.CompleteAsync().ConfigureAwait(false);
        }
    }

    private static async Task TranscribeViaSdkAsync(
        Stream pcmStream,
        IRealtimeSpeechToTextClient realtimeSpeechToText,
        WebSocket browser,
        SemaphoreSlim sendGate,
        HttpContext context,
        string sessionId,
        string captureId,
        long speechEpoch,
        Ulid tenant,
        Ulid principal,
        string? connectionId,
        ILogger logger,
        CancellationToken token)
    {
        string? accumulatedFinalTranscript = null;
        string? bestFinalTranscript = null;
        var admitted = false;
        var providerFailed = false;

        async Task SendBrowserJsonAsync(object payload, CancellationToken ct)
        {
            if (browser.State != WebSocketState.Open)
                return;
            await sendGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (browser.State == WebSocketState.Open)
                    await SendJsonAsync(browser, payload, ct).ConfigureAwait(false);
            }
            finally
            {
                sendGate.Release();
            }
        }

        await using (pcmStream.ConfigureAwait(false))
        {
            try
            {
                var result = await realtimeSpeechToText.TranscribePcmAsync(
                    pcmStream,
                    token,
                    onPartialTranscript: async (partial, ct) =>
                    {
                        if (providerFailed || string.IsNullOrWhiteSpace(partial.Text))
                            return;
                        await SendBrowserJsonAsync(
                            new { type = "transcript-partial", captureId, speechEpoch, text = partial.Text.Trim(), authoritative = false },
                            ct).ConfigureAwait(false);
                    },
                    onFinalTranscript: async (turn, ct) =>
                    {
                        if (providerFailed || string.IsNullOrWhiteSpace(turn.Text))
                            return;
                        accumulatedFinalTranscript = MergeTranscriptSegment(accumulatedFinalTranscript, turn.Text.Trim());
                        if (accumulatedFinalTranscript.Length > (bestFinalTranscript?.Length ?? 0))
                            bestFinalTranscript = accumulatedFinalTranscript;

                        if (!admitted)
                        {
                            admitted = await AdmitFinalTranscriptAsync(
                                context, sessionId, captureId, speechEpoch,
                                bestFinalTranscript!, tenant, principal, ct, connectionId).ConfigureAwait(false);
                            if (!admitted)
                            {
                                providerFailed = true;
                                await SendBrowserJsonAsync(
                                    new { type = "error", captureId, speechEpoch, text = "Voice task could not be submitted.", authoritative = false },
                                    ct).ConfigureAwait(false);
                                return;
                            }
                        }

                        await SendBrowserJsonAsync(
                            new { type = "transcript-final", captureId, speechEpoch, text = accumulatedFinalTranscript, authoritative = true },
                            ct).ConfigureAwait(false);
                    }).ConfigureAwait(false);

                if (!providerFailed && !token.IsCancellationRequested && !admitted)
                {
                    var finalFromResult = string.Join(" ", result.FinalTranscripts.Where(static t => !string.IsNullOrWhiteSpace(t)).Select(static t => t.Trim()));
                    if (!string.IsNullOrWhiteSpace(finalFromResult))
                    {
                        bestFinalTranscript = MergeTranscriptSegment(bestFinalTranscript, finalFromResult);
                        admitted = await AdmitFinalTranscriptAsync(
                            context, sessionId, captureId, speechEpoch,
                            bestFinalTranscript, tenant, principal, token, connectionId).ConfigureAwait(false);
                        if (!admitted)
                        {
                            providerFailed = true;
                            await SendBrowserJsonAsync(
                                new { type = "error", captureId, speechEpoch, text = "Voice task could not be submitted.", authoritative = false },
                                token).ConfigureAwait(false);
                        }
                        else
                        {
                            await SendBrowserJsonAsync(
                                new { type = "transcript-final", captureId, speechEpoch, text = bestFinalTranscript, authoritative = true },
                                token).ConfigureAwait(false);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                providerFailed = true;
                logger.LogWarning("Realtime SDK speech-to-text failed with {ExceptionType}.", exception.GetType().Name);
                try
                {
                    await SendBrowserJsonAsync(
                        new { type = "error", captureId, speechEpoch, text = "Voice transcription provider unavailable.", authoritative = false },
                        CancellationToken.None).ConfigureAwait(false);
                }
                catch (WebSocketException) { }
            }
        }
    }

    internal static bool TryCreateWorkerUri(string? value, bool localOnly, out Uri? result)
    {
        result = null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var endpoint) ||
            (endpoint.Scheme != Uri.UriSchemeHttp && endpoint.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(endpoint.UserInfo) || !string.IsNullOrEmpty(endpoint.Query) ||
            !string.IsNullOrEmpty(endpoint.Fragment))
            return false;
        result = new UriBuilder(endpoint)
        {
            Scheme = endpoint.Scheme == "https" ? "wss" : "ws",
            Path = localOnly ? "/internal/v1/realtime/local" : "/internal/v1/realtime"
        }.Uri;
        return true;
    }

    private static async Task RelayBrowserToWorkerAsync(
        WebSocket browser,
        WebSocket worker,
        string captureId,
        long speechEpoch,
        TimeSpan idleTimeout,
        TimeProvider timeProvider,
        CancellationToken token)
    {
        var buffer = new byte[MaxFrameBytes];
        long total = 0;
        while (browser.State == WebSocketState.Open && worker.State == WebSocketState.Open && !token.IsCancellationRequested)
        {
            WebSocketReceiveResult result;
            using (var idleScope = new TimeoutScope(idleTimeout, timeProvider, token))
            {
                try
                {
                    result = await browser.ReceiveAsync(buffer, idleScope.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && idleScope.IsCancellationRequested)
                {
                    await CloseAsync(browser, WebSocketCloseStatus.PolicyViolation, "idle_timeout", CancellationToken.None).ConfigureAwait(false);
                    break;
                }
            }
            if (result.MessageType == WebSocketMessageType.Close)
                break;
            if (result.MessageType == WebSocketMessageType.Binary)
            {
                if (result.Count == 0 || result.Count > MaxFrameBytes || (result.Count & 1) != 0 || (total += result.Count) > MaxPcmBytes)
                    throw new InvalidDataException("PCM16 frame is invalid or exceeds the capture limit.");
                await worker.SendAsync(buffer.AsMemory(0, result.Count), WebSocketMessageType.Binary, result.EndOfMessage, token).ConfigureAwait(false);
            }
            else if (result.MessageType == WebSocketMessageType.Text)
            {
                var text = await CompleteTextMessageAsync(browser, buffer, result, MaxHandshakeBytes, idleTimeout, timeProvider, token).ConfigureAwait(false);
                if (text is null)
                    break;
                if (IsEndStreamControl(text))
                    await worker.SendAsync(Encoding.UTF8.GetBytes("{\"type\":\"endStream\"}"), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
            }
        }
    }

    internal static async Task RelayWorkerToBrowserAsync(WebSocket worker, WebSocket browser, HttpContext context, string sessionId, string captureId, long speechEpoch, Ulid tenant, Ulid principal, CancellationToken token, ILogger logger, string? connectionId = null)
    {
        var admissionPolicy = context.RequestServices.GetService<IVoiceTranscriptAdmissionPolicy>();
        var timeouts = context.RequestServices.GetService<VoiceRealtimeTimeouts>() ?? VoiceRealtimeTimeouts.Default;
        var timeProvider = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        string? bestFinalTranscript = null;
        string? accumulatedFinalTranscript = null;
        var admitted = false;
        var providerFailed = false;
        try
        {
            while (worker.State == WebSocketState.Open && browser.State == WebSocketState.Open && !token.IsCancellationRequested)
            {
                var received = await ReceiveMessageAsync(worker, MaxFrameBytes, timeouts.IdleTimeout, timeProvider, token).ConfigureAwait(false);
                if (received.Outcome == ReceiveOutcome.Closed)
                {
                    logger.LogInformation("Realtime transcription worker closed with status {CloseStatus}.", received.CloseStatus);
                    break;
                }
                if (received.Outcome == ReceiveOutcome.TimedOut)
                {
                    logger.LogWarning("Realtime transcription worker timed out waiting for next frame.");
                    await CloseAsync(browser, WebSocketCloseStatus.PolicyViolation, "idle_timeout", CancellationToken.None).ConfigureAwait(false);
                    break;
                }
                if (received.Outcome == ReceiveOutcome.MessageTooBig)
                {
                    logger.LogWarning("Realtime transcription worker message exceeded maximum frame size.");
                    await CloseAsync(browser, WebSocketCloseStatus.MessageTooBig, "provider_message_too_large", CancellationToken.None).ConfigureAwait(false);
                    break;
                }
                if (received.MessageType != WebSocketMessageType.Text || received.Payload is null)
                    continue;

                var provider = Encoding.UTF8.GetString(received.Payload);
                JsonDocument document;
                try
                {
                    document = JsonDocument.Parse(provider);
                }
                catch (JsonException)
                {
                    logger.LogWarning("Realtime transcription provider sent invalid JSON.");
                    await CloseAsync(browser, WebSocketCloseStatus.InvalidPayloadData, "invalid_provider_message", CancellationToken.None).ConfigureAwait(false);
                    break;
                }

                using (document)
                {
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                    {
                        logger.LogWarning("Realtime transcription provider sent non-object JSON payload.");
                        await CloseAsync(browser, WebSocketCloseStatus.InvalidPayloadData, "invalid_provider_message", CancellationToken.None).ConfigureAwait(false);
                        break;
                    }
                    var type = root.TryGetProperty("type", out var typeValue) ? typeValue.GetString() : null;
                    LogProviderEvent(logger, type);
                    var text = root.TryGetProperty("text", out var textValue) ? textValue.GetString() : root.TryGetProperty("transcript", out var transcript) ? transcript.GetString() : null;
                    var isFinal = root.TryGetProperty("final", out var finalValue) && finalValue.ValueKind == JsonValueKind.True;
                    var speechComplete = string.Equals(type, "speechComplete", StringComparison.OrdinalIgnoreCase);
                    var providerError = string.Equals(type, "error", StringComparison.OrdinalIgnoreCase);
                    providerFailed |= providerError;
                    if (speechComplete && !string.IsNullOrWhiteSpace(text))
                        isFinal = true;
                    if (string.IsNullOrWhiteSpace(text) && !speechComplete && !providerError)
                        continue;

                    var outgoingText = providerError ? "Voice transcription provider unavailable." : text?.Trim() ?? string.Empty;
                    if (isFinal && !string.IsNullOrWhiteSpace(text))
                    {
                        accumulatedFinalTranscript = MergeTranscriptSegment(accumulatedFinalTranscript, text.Trim());
                        outgoingText = accumulatedFinalTranscript;
                        if (outgoingText.Length > (bestFinalTranscript?.Length ?? 0))
                            bestFinalTranscript = outgoingText;
                        if (!providerFailed && !admitted && admissionPolicy?.ShouldAdmitEarly(outgoingText) == true)
                            admitted = await AdmitFinalTranscriptAsync(context, sessionId, captureId, speechEpoch, outgoingText, tenant, principal, token, connectionId, admissionPolicy).ConfigureAwait(false);
                    }

                    if (!providerFailed && !admitted && speechComplete && !string.IsNullOrWhiteSpace(bestFinalTranscript))
                        admitted = await AdmitFinalTranscriptAsync(context, sessionId, captureId, speechEpoch,
                            bestFinalTranscript, tenant, principal, token, connectionId, admissionPolicy).ConfigureAwait(false);

                    if (speechComplete && !string.IsNullOrWhiteSpace(bestFinalTranscript) && !admitted)
                    {
                        providerFailed = true;
                        await SendJsonAsync(browser, new { type = "error", captureId, speechEpoch, text = "Voice task could not be submitted.", authoritative = false }, token).ConfigureAwait(false);
                        break;
                    }

                    var outgoingType = providerError ? "error" : isFinal ? "transcript-final" : speechComplete ? "speech-complete" : "transcript-partial";
                    await SendJsonAsync(browser, new { type = outgoingType, captureId, speechEpoch, text = outgoingText, authoritative = isFinal }, token).ConfigureAwait(false);
                }
            }
        }
        catch (WebSocketException)
        {
            // Preserve the best authoritative transcript even when the provider closes
            // the socket immediately after its final event.
        }

        if (!providerFailed && !token.IsCancellationRequested && !admitted && !string.IsNullOrWhiteSpace(bestFinalTranscript))
            await AdmitFinalTranscriptAsync(context, sessionId, captureId, speechEpoch, bestFinalTranscript, tenant, principal, token, connectionId, admissionPolicy).ConfigureAwait(false);
    }

    internal static void LogProviderEvent(ILogger logger, string? type)
    {
        if (string.Equals(type, "error", StringComparison.OrdinalIgnoreCase))
            logger.LogWarning("Realtime transcription provider reported an error.");
        else
            logger.LogInformation("Realtime transcription event type {EventType}.",
                string.Equals(type, "speechComplete", StringComparison.OrdinalIgnoreCase) ? "speechComplete" : "other");
    }

    internal static async Task<bool> AdmitFinalTranscriptAsync(HttpContext context, string sessionId, string captureId, long speechEpoch, string transcript, Ulid tenant, Ulid principal, CancellationToken token, string? connectionId, IVoiceTranscriptAdmissionPolicy? admissionPolicy = null)
    {
        var dispatcher = context.RequestServices.GetService<IHostTaskExecutionDispatcher>();
        if (dispatcher is null || context.RequestServices.GetService<IHostTaskExecutionAuthorizer>() is null || context.RequestServices.GetService<IHostTaskExecutor>() is null)
            return false;
        var origin = connectionId is null ? HostTaskOrigin.NonInteractive : HostTaskOrigin.MiniComposer;
        using var presence = connectionId is null ? null :
            context.RequestServices.GetService<InMemorySessionStore>()?.TryClaimSoleConnection(new SessionId(Ulid.Parse(sessionId)));
        if (connectionId is not null && (presence is null || !string.Equals(presence.ConnectionId, connectionId, StringComparison.Ordinal)))
            return false;

        var dedupeStore = context.RequestServices.GetService<BoundedTurnDedupeStore>() ?? DefaultTurnDedupeStore;
        var timeProvider = context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        var dedupeKey = $"{tenant}:{principal}:{sessionId}:{captureId}:{speechEpoch}";
        var now = timeProvider.GetUtcNow();
        if (dedupeStore.TryContains(dedupeKey, now))
            return true;

        var idempotency = $"voice:{captureId}:{speechEpoch}";
        admissionPolicy ??= context.RequestServices.GetService<IVoiceTranscriptAdmissionPolicy>();
        var taskMessage = admissionPolicy is null ? transcript : admissionPolicy.NormalizeTranscript(transcript);
        var request = new TaskRequest(idempotency, taskMessage, sessionId)
        {
            BoundConnectionId = presence?.ConnectionId,
            BoundAuthorization = HostTaskAuthorizationCapture.Capture(context.User, new TenantId(tenant), new PrincipalId(principal))
        };
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{(int)origin}\n{request.ClientTaskId}\n{taskMessage}\n{sessionId}")));
        var result = await dispatcher.AcceptAsync(request, idempotency, fingerprint,
            new TenantId(tenant), new PrincipalId(principal), token, origin).ConfigureAwait(false);
        if (result.Status == ExecutionAdmissionStatus.Accepted)
        {
            dedupeStore.Record(dedupeKey, timeProvider.GetUtcNow());
            return true;
        }
        return false;
    }

    private static string MergeTranscriptSegment(string? accumulated, string segment)
    {
        if (string.IsNullOrWhiteSpace(accumulated))
            return segment;
        if (segment.StartsWith(accumulated, StringComparison.OrdinalIgnoreCase))
            return segment;
        if (accumulated.EndsWith(segment, StringComparison.OrdinalIgnoreCase))
            return accumulated;
        return $"{accumulated} {segment}";
    }

    internal static bool TryValidateHandshake(string json, string expectedSession, out string captureId, out long speechEpoch, out string? connectionId)
    {
        captureId = string.Empty;
        speechEpoch = 0;
        connectionId = null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("sessionId", out var session) || session.ValueKind != JsonValueKind.String || !string.Equals(session.GetString(), expectedSession, StringComparison.Ordinal) ||
                !root.TryGetProperty("captureId", out var capture) || capture.ValueKind != JsonValueKind.String || !Guid.TryParse(capture.GetString(), out _) ||
                !root.TryGetProperty("speechEpoch", out var epoch) || epoch.ValueKind != JsonValueKind.Number || !epoch.TryGetInt64(out speechEpoch) || speechEpoch <= 0 ||
                !root.TryGetProperty("sampleRate", out var rate) || rate.ValueKind != JsonValueKind.Number || !rate.TryGetInt32(out var sampleRate) || sampleRate != 24_000 ||
                !root.TryGetProperty("channels", out var channels) || channels.ValueKind != JsonValueKind.Number || !channels.TryGetInt32(out var channelCount) || channelCount != 1 ||
                !root.TryGetProperty("bitsPerSample", out var bits) || bits.ValueKind != JsonValueKind.Number || !bits.TryGetInt32(out var bitsPerSample) || bitsPerSample != 16)
                return false;
            captureId = capture.GetString()!;
            if (root.TryGetProperty("clientConnectionId", out var connection) && connection.ValueKind != JsonValueKind.Null)
            {
                if (connection.ValueKind != JsonValueKind.String || !UlidTryParse(connection.GetString(), out _))
                    return false;
                connectionId = connection.GetString();
            }
            return true;
        }
        catch (JsonException) { return false; }
    }

    private static bool IsEndStreamControl(string text)
    {
        if (string.Equals(text, "endStream", StringComparison.Ordinal))
            return true;
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("type", out var type)
                && string.Equals(type.GetString(), "endStream", StringComparison.Ordinal);
        }
        catch (JsonException) { return false; }
    }

    private static async Task<(bool Ok, string CaptureId, long SpeechEpoch, string? ConnectionId)> ReceiveAndValidateHandshakeAsync(
        WebSocket browser,
        string expectedSession,
        TimeSpan timeout,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var received = await ReceiveMessageAsync(browser, MaxHandshakeBytes, timeout, timeProvider, cancellationToken).ConfigureAwait(false);
        if (received.Outcome == ReceiveOutcome.TimedOut)
        {
            await CloseAsync(browser, WebSocketCloseStatus.PolicyViolation, "handshake_timeout", CancellationToken.None).ConfigureAwait(false);
            return (false, string.Empty, 0, null);
        }
        if (received.Outcome == ReceiveOutcome.MessageTooBig)
        {
            await CloseAsync(browser, WebSocketCloseStatus.MessageTooBig, "handshake_too_large", CancellationToken.None).ConfigureAwait(false);
            return (false, string.Empty, 0, null);
        }
        if (received.Outcome != ReceiveOutcome.Ok || received.MessageType != WebSocketMessageType.Text || received.Payload is null)
        {
            await CloseAsync(browser, WebSocketCloseStatus.InvalidPayloadData, "invalid_handshake", cancellationToken).ConfigureAwait(false);
            return (false, string.Empty, 0, null);
        }

        var json = Encoding.UTF8.GetString(received.Payload);
        if (!TryValidateHandshake(json, expectedSession, out var captureId, out var speechEpoch, out var connectionId))
        {
            await CloseAsync(browser, WebSocketCloseStatus.InvalidPayloadData, "invalid_handshake", cancellationToken).ConfigureAwait(false);
            return (false, string.Empty, 0, null);
        }
        return (true, captureId, speechEpoch, connectionId);
    }

    private static async Task<(WebSocketMessageType MessageType, byte[] Payload)?> ReceiveWorkerMessageAsync(
        WebSocket socket,
        TimeSpan timeout,
        TimeProvider timeProvider,
        CancellationToken token)
    {
        var received = await ReceiveMessageAsync(socket, MaxFrameBytes, timeout, timeProvider, token).ConfigureAwait(false);
        if (received.Outcome != ReceiveOutcome.Ok || received.Payload is null ||
            received.MessageType is not (WebSocketMessageType.Text or WebSocketMessageType.Binary))
            return null;
        return (received.MessageType, received.Payload);
    }

    private static async Task<string?> CompleteTextMessageAsync(
        WebSocket socket,
        byte[] buffer,
        WebSocketReceiveResult firstResult,
        int maxBytes,
        TimeSpan idleTimeout,
        TimeProvider timeProvider,
        CancellationToken token)
    {
        if (firstResult.Count > maxBytes)
        {
            await CloseAsync(socket, WebSocketCloseStatus.MessageTooBig, "control_message_too_large", CancellationToken.None).ConfigureAwait(false);
            return null;
        }
        if (firstResult.EndOfMessage)
            return Encoding.UTF8.GetString(buffer, 0, firstResult.Count);

        using var ms = new MemoryStream(Math.Min(maxBytes, Math.Max(256, firstResult.Count * 2)));
        ms.Write(buffer, 0, firstResult.Count);
        while (socket.State == WebSocketState.Open && !token.IsCancellationRequested)
        {
            WebSocketReceiveResult next;
            using (var idleScope = new TimeoutScope(idleTimeout, timeProvider, token))
            {
                try
                {
                    next = await socket.ReceiveAsync(buffer, idleScope.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && idleScope.IsCancellationRequested)
                {
                    await CloseAsync(socket, WebSocketCloseStatus.PolicyViolation, "idle_timeout", CancellationToken.None).ConfigureAwait(false);
                    return null;
                }
            }
            if (next.MessageType == WebSocketMessageType.Close)
                return null;
            if (ms.Length + next.Count > maxBytes)
            {
                await CloseAsync(socket, WebSocketCloseStatus.MessageTooBig, "control_message_too_large", CancellationToken.None).ConfigureAwait(false);
                return null;
            }
            ms.Write(buffer, 0, next.Count);
            if (next.EndOfMessage)
                return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
        }
        return null;
    }

    private static async Task<ReceivedMessage> ReceiveMessageAsync(
        WebSocket socket,
        int maxBytes,
        TimeSpan timeout,
        TimeProvider timeProvider,
        CancellationToken token)
    {
        var chunk = new byte[maxBytes];
        MemoryStream? stream = null;
        WebSocketMessageType? messageType = null;
        var totalBytes = 0;

        try
        {
            using var timeoutScope = new TimeoutScope(timeout, timeProvider, token);
            while (true)
            {
                WebSocketReceiveResult result;
                try
                {
                    result = await socket.ReceiveAsync(chunk, timeoutScope.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested && timeoutScope.IsCancellationRequested)
                {
                    return new ReceivedMessage(ReceiveOutcome.TimedOut, WebSocketMessageType.Text, null, null);
                }

                if (result.MessageType == WebSocketMessageType.Close)
                    return new ReceivedMessage(ReceiveOutcome.Closed, WebSocketMessageType.Close, null, result.CloseStatus);

                messageType ??= result.MessageType;
                totalBytes += result.Count;
                if (totalBytes > maxBytes)
                    return new ReceivedMessage(ReceiveOutcome.MessageTooBig, messageType.Value, null, null);

                if (result.EndOfMessage && stream is null)
                    return new ReceivedMessage(ReceiveOutcome.Ok, messageType.Value, chunk[..result.Count], null);

                stream ??= new MemoryStream(Math.Min(maxBytes, Math.Max(4096, result.Count * 2)));
                stream.Write(chunk, 0, result.Count);
                if (result.EndOfMessage)
                    return new ReceivedMessage(ReceiveOutcome.Ok, messageType.Value, stream.ToArray(), null);
            }
        }
        finally
        {
            stream?.Dispose();
        }
    }

    private enum ReceiveOutcome
    {
        Ok,
        Closed,
        MessageTooBig,
        TimedOut
    }

    private readonly record struct ReceivedMessage(
        ReceiveOutcome Outcome,
        WebSocketMessageType MessageType,
        byte[]? Payload,
        WebSocketCloseStatus? CloseStatus);

    private readonly struct TimeoutScope : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        private readonly CancellationTokenRegistration _registration;

        public TimeoutScope(TimeSpan timeout, TimeProvider timeProvider, CancellationToken outerToken)
        {
            _cts = new CancellationTokenSource(timeout, timeProvider);
            _registration = outerToken.CanBeCanceled
                ? outerToken.UnsafeRegister(static state => ((CancellationTokenSource)state!).Cancel(), _cts)
                : default;
        }

        public CancellationToken Token => _cts.Token;
        public bool IsCancellationRequested => _cts.IsCancellationRequested;

        public void Dispose()
        {
            _registration.Dispose();
            _cts.Dispose();
        }
    }

    private static Task SendJsonAsync(WebSocket socket, object value, CancellationToken token) => socket.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, JsonOptions)), WebSocketMessageType.Text, true, token);
    internal static async Task CloseAsync(WebSocket socket, WebSocketCloseStatus status, string reason, CancellationToken token)
    {
        try
        { await socket.CloseAsync(status, reason, token).ConfigureAwait(false); }
        catch (WebSocketException) { }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
    private static bool TryIdentity(HttpContext context, out Ulid tenant, out Ulid principal)
    {
        tenant = default;
        principal = default;
        return UlidTryParse(context.User.FindFirstValue("tenant_id"), out tenant) && UlidTryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context.User.FindFirstValue("sub"), out principal);
    }
    private static bool UlidTryParse(string? text, out Ulid value) { try { value = Ulid.Parse(text ?? string.Empty); return value != default && string.Equals(value.ToString(), text, StringComparison.Ordinal); } catch (FormatException) { value = default; return false; } }
}
