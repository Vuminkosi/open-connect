using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Markdig;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using MudBlazor;
using OpenConnect.Abstractions;
using OpenConnect.Client;
using OpenConnect.Components.Contracts;

namespace OpenConnect.Components.Blazor;

/// <summary>
/// Anchored floating-assistant composer (text-only, real gateway).
/// Closed renders the FAB only; open renders a fixed bubble anchored above the
/// FAB with a tail so host layout never reflows. <see cref="ComposerPlacement.Attached"/>
/// is the attached mode: inline bubble with no FAB, tail, or drag handle.
/// </summary>
public partial class MiniComposer : ComponentBase, IAsyncDisposable
{
    private const int MaxInputLengthHardCap = 8000;
    private static readonly MarkdownPipeline SpeechMarkdownPipeline = new MarkdownPipelineBuilder().UseAdvancedExtensions().Build();

    private bool _open;
    private bool _openedOnce;
    private bool _micOn = false;
    private bool _speechOn = true;
    private bool _sending;
    private bool _disposed;
    private bool _dragAttached;
    private bool _enterAttached;
    private string _draft = string.Empty;
    private string _editorId = $"oc-editor-{Guid.NewGuid():N}";
    private string? _pendingIdempotencyKey;
    private string? _pendingTaskId;
    private string? _pendingSubmissionDraft;
    private string? _pendingSubmissionSessionId;
    private bool _pendingSubmissionDisplayed;
    private CancellationTokenSource? _sendCts;
    private TaskId? _activeTaskId;
    private bool _admissionInFlight;
    private bool _stopRequested;
    private readonly HashSet<TaskId> _cancellingTaskIds = [];
    private ElementReference _panelRef;
    private ElementReference _handleRef;
    private DotNetObjectReference<MiniComposer>? _dotNetRef;
    private bool _voiceActive;
    private bool _duplexVoiceActive;
    private bool _duplexMuted;
    private string? _duplexStatus;
    private string? _duplexError;
    private Task? _sessionCreationTask;
    private bool _sessionCreationFailed;
    private int _inputRenderKey;
    private MudMenu? _settingsMenu;
    private readonly object _speechSync = new();
    private int _speechCursor;
    private readonly Queue<SpeechSegment> _speechQueue = new();
    private CancellationTokenSource? _speechCts;
    private bool _speechWorkerRunning;
    private int _spokenResponseCharacters;
    private int _beingSpokenStart = -1;
    private int _beingSpokenEnd = -1;
    private string? _speechDisplayText;
    private string? _speechError;
    private string? _copiedResponse;
    private readonly object _navigatorActionSync = new();
    private long _appliedNavigatorActionVersion;
    private long _inFlightNavigatorActionVersion;
    private (string? SessionId, int MessageCount, long Sequence)? _lastSpeechResponseCompleted;

    private sealed record SpeechSegment(string Text, int StartCursor, int EndCursor);

    /// <summary>Optional absolute voice WebSocket endpoint. Defaults to the current origin gateway route.</summary>
    [Parameter] public string? VoiceEndpoint { get; set; }

    /// <summary>Optionally issues a single-use voice connection ticket for the current session.</summary>
    [Parameter] public Func<string, string?>? VoiceConnectionTicket { get; set; }

    /// <summary>Optionally issues a single-use voice ticket asynchronously for the current session.</summary>
    [Parameter] public Func<string, CancellationToken, Task<string?>>? VoiceConnectionTicketAsync { get; set; }

    private bool _voiceTicketPending;
    private bool _voiceTicketCancelled;
    private CancellationTokenSource? _voiceTicketCts;

    private void CancelPendingVoiceTicket()
    {
        _voiceTicketCancelled = true;
        try
        { _voiceTicketCts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private async Task<string?> GetVoiceConnectionTicketAsync(string sessionId)
    {
        if (VoiceConnectionTicketAsync is null)
            return VoiceConnectionTicket?.Invoke(sessionId);
        _voiceTicketCancelled = false;
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _voiceTicketCts = cancellation;
        string? ticket;
        try
        { ticket = await VoiceConnectionTicketAsync(sessionId, cancellation.Token).WaitAsync(cancellation.Token).ConfigureAwait(false); }
        finally { _voiceTicketCts = null; }
        return !string.IsNullOrWhiteSpace(ticket) ? ticket : throw new InvalidOperationException("Voice connection authorization is unavailable.");
    }

    /// <summary>Optional host-provided voice input availability; null preserves the host's existing behavior.</summary>
    [Parameter] public bool? VoiceInputAvailable { get; set; }

    /// <summary>Whether the host is checking voice input availability.</summary>
    [Parameter] public bool VoiceInputChecking { get; set; }

    /// <summary>
    /// Opt-in continuous full-duplex Live Voice (<c>openconnect.voice.v2</c>) mode.
    /// Defaults to <see langword="false"/> so existing v1 push-to-talk behavior is unchanged.
    /// </summary>
    [Parameter] public bool EnableContinuousVoice { get; set; }

    /// <summary>Opt-in Linked Devices entry point inside Composer Settings for desktop QR pairing.</summary>
    [Parameter] public bool EnableLinkedDevices { get; set; }

    /// <summary>Opt-in IMessaging inbox entry point inside Composer Settings.</summary>
    [Parameter] public bool EnableMessaging { get; set; }

    /// <summary>Invoked when the user opens Linked Devices from Composer Settings.</summary>
    [Parameter] public EventCallback OnOpenLinkedDevices { get; set; }

    /// <summary>Invoked when the user opens IMessaging from Composer Settings.</summary>
    [Parameter] public EventCallback OnOpenMessaging { get; set; }

    [CascadingParameter(Name = "MessagingProvider")] private Messaging.MessagingProvider? MessagingProvider { get; set; }

    private bool _showBuiltInLinkedDevices;
    private bool _showBuiltInMessaging;

    private int MessagingUnreadCount => MessagingProvider?.TotalUnreadCount ?? 0;

    private async Task OpenLinkedDevicesAsync()
    {
        if (_settingsMenu is not null)
        {
            await _settingsMenu.CloseMenuAsync();
        }

        if (OnOpenLinkedDevices.HasDelegate)
        {
            await OnOpenLinkedDevices.InvokeAsync();
        }
        else
        {
            _showBuiltInMessaging = false;
            _showBuiltInLinkedDevices = !_showBuiltInLinkedDevices;
            StateHasChanged();
        }
    }

    private async Task OpenMessagingAsync()
    {
        if (_settingsMenu is not null)
        {
            await _settingsMenu.CloseMenuAsync();
        }

        if (OnOpenMessaging.HasDelegate)
        {
            await OnOpenMessaging.InvokeAsync();
        }
        else
        {
            _showBuiltInLinkedDevices = false;
            _showBuiltInMessaging = !_showBuiltInMessaging;
            StateHasChanged();
        }
    }

    private void CloseBuiltInMessagingPanels()
    {
        _showBuiltInLinkedDevices = false;
        _showBuiltInMessaging = false;
    }

    private bool VoiceInputBlocked => VoiceInputChecking || VoiceInputAvailable == false;

    private bool IsDuplexSpeaking => _duplexVoiceActive && string.Equals(_duplexStatus, "speaking", StringComparison.Ordinal);

    private bool CanStop => IsLoading || _sending || IsDuplexSpeaking;

    private string StopActionLabel => IsDuplexSpeaking ? "Stop speaking" : "Stop reply";

    private string MicrophoneActionLabel => _duplexVoiceActive
        ? (_duplexMuted ? "Unmute microphone" : "Mute microphone")
        : (_micOn ? "Turn off microphone" : "Turn on microphone");

    private string MicrophoneStatusLabel => _duplexVoiceActive
        ? (_duplexMuted ? "Muted" : "Mic on")
        : (_micOn ? "Mic on" : "Mic off");

    private string? ContinuousVoiceStatusLabel => (_duplexStatus ?? Session?.ContinuousVoiceStatus) switch
    {
        "listening" => "Listening",
        "thinking" => "Thinking…",
        "speaking" => "Speaking",
        "muted" => "Muted",
        "awaiting_confirmation" => "Awaiting confirmation",
        "unavailable" => "Unavailable",
        _ => null
    };

    [Inject] private IOpenConnectClient Client { get; set; } = default!;

    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private IDialogService DialogService { get; set; } = default!;
    [Inject] private IServiceProvider? Services { get; set; }

    [CascadingParameter] private ComposerSession Session { get; set; } = default!;

    [CascadingParameter(Name = "OpenConnectProvider")] private OpenConnectProvider? Provider { get; set; }

    /// <summary>
    /// BottomRight (default) renders the anchored FAB + bubble. Attached renders
    /// the bubble in place with no FAB, tail, or drag handle. Other placements
    /// behave as floating. Local mapping: contract value Attached = attached mode.
    /// </summary>
    [Parameter] public ComposerPlacement Placement { get; set; } = ComposerPlacement.BottomRight;

    [Parameter] public ComposerCloseBehavior CloseBehavior { get; set; } = ComposerCloseBehavior.MinimizeOnly;

    [Parameter] public string AssistantName { get; set; } = "Assistant";

    [Parameter] public string Placeholder { get; set; } = "Ask…";

    /// <summary>Optional suggestion chips shown above the input.</summary>
    [Parameter] public IReadOnlyList<string>? Suggestions { get; set; }

    /// <summary>Receives content-free playback lifecycle events from the client audio player.</summary>
    [Parameter] public EventCallback<ComposerSpeechPlaybackEvent> SpeechPlaybackChanged { get; set; }

    /// <summary>Maximum input characters; clamped to the 8000 contract cap.</summary>
    [Parameter] public int MaxInputLength { get; set; } = 8000;

    /// <summary>Whether the bubble starts open. Closed (FAB only) is the default.</summary>
    [Parameter] public bool StartOpen { get; set; }

    /// <summary>Icon displayed on the floating activator button. Defaults to the agent icon (<see cref="Icons.Material.Filled.SmartToy"/>).</summary>
    [Parameter] public string FabIcon { get; set; } = Icons.Material.Filled.SmartToy;

    /// <summary>Optional custom CSS class for the floating FAB.</summary>
    [Parameter] public string? FabClass { get; set; }

    /// <summary>Optional custom CSS style for the floating FAB.</summary>
    [Parameter] public string? FabStyle { get; set; }

    private bool IsAttached => Placement == ComposerPlacement.Attached;

    private bool ShowFab => !IsAttached;

    private int EffectiveMaxLength => Math.Min(Math.Max(MaxInputLength, 1), MaxInputLengthHardCap);

    private bool IsLoading => Session is not null
        && (Session.Connection == ComposerConnectionState.Streaming
            || Session.Connection == ComposerConnectionState.Connecting);

    private bool CanType => true;

    private bool CanSend => !IsLoading && !_sending && !string.IsNullOrWhiteSpace(_draft);

    private IReadOnlyList<ComposerMessage> VisibleMessages
    {
        get
        {
            var all = Session?.Messages ?? Array.Empty<ComposerMessage>();
            var exchanges = new List<List<ComposerMessage>>();
            List<ComposerMessage>? current = null;
            foreach (var message in all)
            {
                if (message.Role == "user")
                {
                    if (current is not null)
                        exchanges.Add(current);
                    current = new List<ComposerMessage>();
                }
                if (current is not null && (current.Count == 0 || current[^1].Role != message.Role || !string.Equals(current[^1].Text, message.Text, StringComparison.Ordinal)))
                    current.Add(message);
            }
            if (current is not null)
                exchanges.Add(current);
            return exchanges.TakeLast(2).SelectMany(exchange => exchange).ToList();
        }
    }

    private string? SentMessage => VisibleMessages.LastOrDefault(m => m.Role == "user")?.Text;

    private string? ResponseText => !string.IsNullOrEmpty(Session?.StreamingText)
        ? Session.StreamingText
        : VisibleMessages.LastOrDefault(m => m.Role == "assistant")?.Text;

    private string? LivePartialTranscript => Session?.LivePartialTranscript;

    private CancellationTokenSource? _planningAckCts;
    private int _planningAckStage;

    private string MotionClass => IsLoading ? "oc-status__motion--thinking" :
        StatusText?.Contains("connect", StringComparison.OrdinalIgnoreCase) == true ? "oc-status__motion--connecting" :
        "oc-status__motion--pulse";

    private string StatusText
    {
        get
        {
            if (Session is null)
                return "Not connected";
            if (Session.PendingClientInteraction is { } interaction)
            {
                return interaction.Operation switch
                {
                    "get_context" or "inspect" => "Inspecting the current page and available controls…",
                    "navigate" => "Opening the target page for you…",
                    "highlight" => "Highlighting the relevant section on screen…",
                    "clear_highlight" => "Clearing page highlights…",
                    "click" or "set_value" or "select" or "select_tab" or "open" or "close" => "Running the requested page action…",
                    _ => "Coordinating live page actions…"
                };
            }
            if (_duplexVoiceActive && ContinuousVoiceStatusLabel is { Length: > 0 } voiceStatus)
                return voiceStatus;
            if (!_duplexVoiceActive && string.Equals(_duplexStatus, "unavailable", StringComparison.Ordinal))
                return "Unavailable";
            if (Session.Connection == ComposerConnectionState.Streaming || _sending)
            {
                if (!string.IsNullOrWhiteSpace(Session.StreamingText))
                    return "Replying…";
                return _planningAckStage switch
                {
                    0 => "Thinking…",
                    1 => "Still working — checking the page structure and relevant sections…",
                    2 => "Still planning — verifying details and preparing your guided walkthrough…",
                    _ => "Almost ready — finishing up the walkthrough and highlights…"
                };
            }
            return Session.Connection switch
            {
                ComposerConnectionState.Connecting => "Connecting…",
                ComposerConnectionState.Reconnecting => "Reconnecting…",
                ComposerConnectionState.Error => "Connection issue",
                _ => Session.SessionId is null ? "No session" : "Ready",
            };
        }
    }

    private void SyncPlanningAckTimer()
    {
        var waitingForPlan = !_disposed && Session is not null &&
            (Session.Connection == ComposerConnectionState.Streaming || _sending) &&
            string.IsNullOrWhiteSpace(Session.StreamingText);
        if (!waitingForPlan)
        {
            if (_planningAckCts is not null)
            {
                try
                { _planningAckCts.Cancel(); }
                catch (ObjectDisposedException) { }
                _planningAckCts.Dispose();
                _planningAckCts = null;
            }
            _planningAckStage = 0;
            return;
        }
        if (_planningAckCts is not null)
            return;
        var cts = new CancellationTokenSource();
        _planningAckCts = cts;
        _planningAckStage = 0;
        _ = RunPlanningAckLoopAsync(cts);
    }

    private async Task RunPlanningAckLoopAsync(CancellationTokenSource cts)
    {
        try
        {
            while (!cts.IsCancellationRequested && _planningAckStage < 3)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(3500), cts.Token).ConfigureAwait(false);
                if (cts.IsCancellationRequested || _disposed)
                    break;
                _planningAckStage++;
                await InvokeAsync(StateHasChanged).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private string CloseLabel => CloseBehavior switch
    {
        ComposerCloseBehavior.MinimizeOnly => "Minimize assistant",
        ComposerCloseBehavior.CancelActiveTask => "Stop reply and close",
        ComposerCloseBehavior.EndSession => "End session and close",
        _ => $"Close {AssistantName}",
    };

    private static MarkupString RenderMarkdown(string? source)
    {
        var encoded = WebUtility.HtmlEncode(source ?? string.Empty);
        var lines = encoded.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var output = new StringBuilder();
        var inList = false;

        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd();
            if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
            {
                if (!inList)
                { output.Append("<ul>"); inList = true; }
                output.Append("<li>").Append(RenderInline(line[2..])).Append("</li>");
                continue;
            }

            if (inList)
            { output.Append("</ul>"); inList = false; }
            if (line.Length == 0)
            { output.Append("<br />"); continue; }
            if (line.StartsWith("### ", StringComparison.Ordinal))
                output.Append("<h5>").Append(RenderInline(line[4..])).Append("</h5>");
            else if (line.StartsWith("## ", StringComparison.Ordinal))
                output.Append("<h4>").Append(RenderInline(line[3..])).Append("</h4>");
            else if (line.StartsWith("# ", StringComparison.Ordinal))
                output.Append("<h3>").Append(RenderInline(line[2..])).Append("</h3>");
            else
                output.Append("<span>").Append(RenderInline(line)).Append("</span><br />");
        }

        if (inList)
            output.Append("</ul>");
        return new MarkupString(output.ToString());
    }

    private string CopyAriaLabel(string text) => _copiedResponse == text ? "Response copied" : "Copy response to clipboard";
    private string CopyTitle(string text) => _copiedResponse == text ? "Copied" : "Copy response";

    private async Task CopyResponseAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;
        try
        {
            var copied = await JS.InvokeAsync<bool>("ocComposerInput.copy", text).ConfigureAwait(false);
            if (!copied)
                return;
            _copiedResponse = text;
            await InvokeAsync(StateHasChanged).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(1.5)).ConfigureAwait(false);
            if (string.Equals(_copiedResponse, text, StringComparison.Ordinal))
            {
                _copiedResponse = null;
                await InvokeAsync(StateHasChanged).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or JSException or JSDisconnectedException) { }
    }

    private bool ShouldRenderLiveResponse() =>
        !string.Equals(Session?.StreamingText, Session?.Messages.LastOrDefault(message => message.Role == "assistant")?.Text, StringComparison.Ordinal);

    private bool ShouldRenderSpeechProgress(ComposerMessage message) =>
        _speechOn && string.Equals(message.Text, _speechDisplayText, StringComparison.Ordinal) &&
        (_beingSpokenStart >= 0 || _spokenResponseCharacters < message.Text.Length);

    private MarkupString RenderSpeechProgress(string source)
    {
        var spoken = Math.Clamp(_spokenResponseCharacters, 0, source.Length);
        var activeStart = Math.Clamp(_beingSpokenStart, spoken, source.Length);
        var activeEnd = Math.Clamp(_beingSpokenEnd, activeStart, source.Length);
        var output = new StringBuilder();
        if (spoken > 0)
            output.Append("<span class=\"oc-speech-spoken\" style=\"color:var(--mud-palette-text-primary)\">").Append(RenderInline(WebUtility.HtmlEncode(source[..spoken]))).Append("</span>");
        if (activeEnd > activeStart)
            output.Append("<span class=\"oc-speech-speaking\" style=\"color:var(--mud-palette-primary);font-weight:600\">").Append(RenderInline(WebUtility.HtmlEncode(source[activeStart..activeEnd]))).Append("</span>");
        if (activeEnd < source.Length)
            output.Append("<span class=\"oc-speech-pending\" style=\"color:var(--mud-palette-text-disabled);opacity:.55\">").Append(RenderInline(WebUtility.HtmlEncode(source[activeEnd..]))).Append("</span>");
        return new MarkupString(output.ToString());
    }

    private static string StripMarkdown(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var withoutFencedCode = Regex.Replace(
            value,
            @"```[a-zA-Z0-9_+#.-]*\s*[\s\S]*?```",
            " See the highlighted code sample. ",
            RegexOptions.CultureInvariant);

        if (withoutFencedCode.Contains("```", StringComparison.Ordinal))
        {
            var openFence = withoutFencedCode.IndexOf("```", StringComparison.Ordinal);
            withoutFencedCode = withoutFencedCode[..openFence] + " See the highlighted code sample. ";
        }

        var html = Markdown.ToHtml(withoutFencedCode, SpeechMarkdownPipeline);
        var withoutPre = Regex.Replace(html, @"<pre\b[^>]*>[\s\S]*?</pre>", " See the highlighted code sample. ", RegexOptions.Singleline | RegexOptions.CultureInvariant);
        var text = Regex.Replace(withoutPre, @"<!--.*?-->|<[^>]*>", " ", RegexOptions.Singleline | RegexOptions.CultureInvariant);
        return Regex.Replace(WebUtility.HtmlDecode(text), @"\s+", " ", RegexOptions.CultureInvariant).Trim();
    }

    private static string RenderInline(string value)
    {
        value = Regex.Replace(value, @"\[([^\]]+)\]\((https?://[^\s)]+)\)", "<a href=\"$2\" target=\"_blank\" rel=\"noopener noreferrer\">$1</a>", RegexOptions.CultureInvariant);
        value = Regex.Replace(value, @"`([^`]+)`", "<code>$1</code>", RegexOptions.CultureInvariant);
        value = Regex.Replace(value, @"\*\*([^*]+)\*\*", "<strong>$1</strong>", RegexOptions.CultureInvariant);
        value = Regex.Replace(value, @"(?<!\*)\*([^*]+)\*(?!\*)", "<em>$1</em>", RegexOptions.CultureInvariant);
        return value;
    }

    protected override void OnInitialized()
    {
        Session!.Changed += OnSessionChanged;
        if (StartOpen)
        {
            _open = true;
            _openedOnce = true;
        }
    }

    protected override async Task OnParametersSetAsync()
    {
        if (!VoiceInputBlocked)
            return;

        if (_duplexVoiceActive)
        {
            _duplexVoiceActive = false;
            _duplexMuted = false;
            _duplexStatus = "unavailable";
            _micOn = false;
            try
            { await JS.InvokeVoidAsync("ocComposerVoice.stopSession", false, "availability_lost").ConfigureAwait(false); }
            catch (Exception exception) when (exception is JSException or InvalidOperationException or JSDisconnectedException) { }
            Session.FailContinuousVoiceSession("Live voice is unavailable. Text input remains available.");
            return;
        }

        if (!_micOn)
            return;
        _micOn = false;
        if (_voiceActive)
        {
            _voiceActive = false;
            try
            { await JS.InvokeVoidAsync("ocComposerVoice.abort").ConfigureAwait(false); }
            catch (Exception exception) when (exception is JSException or InvalidOperationException or JSDisconnectedException) { }
        }
        if (Session.MicrophoneState == ComposerMicrophoneState.ListeningLive)
            Session.FailLiveListening("Voice input is unavailable. Text input remains available.");
    }

    private void OnSessionChanged()
    {
        if (Session is not null)
        {
            var (navigatorAction, navigatorVersion) = Session.GetPendingNavigatorActionSnapshot();
            if (navigatorAction is null)
            {
                lock (_navigatorActionSync)
                {
                    _appliedNavigatorActionVersion = 0;
                    _inFlightNavigatorActionVersion = 0;
                }
            }
            else if (!_disposed)
            {
                bool shouldApply;
                lock (_navigatorActionSync)
                {
                    shouldApply = navigatorVersion != _appliedNavigatorActionVersion
                        && navigatorVersion != _inFlightNavigatorActionVersion;
                    if (shouldApply)
                        _inFlightNavigatorActionVersion = navigatorVersion;
                }

                if (shouldApply)
                    _ = ApplyNavigatorActionAsync(navigatorAction, navigatorVersion);
            }

            var response = Session.Connection == ComposerConnectionState.Streaming
                ? Session.StreamingText
                : Session.Messages.LastOrDefault(message => message.Role == "assistant")?.Text ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(response))
                _speechDisplayText = response;
            if (_speechOn && !_duplexVoiceActive)
                QueueSpeechSegments(response, Session.Connection != ComposerConnectionState.Streaming);
            TryNotifySpeechResponseCompleted(response);
        }
        SyncPlanningAckTimer();

        _ = InvokeAsync(StateHasChanged);
    }

    private async Task ApplyNavigatorActionAsync(ComposerNavigatorAction navigatorAction, long version)
    {
        try
        {
            await JS.InvokeVoidAsync("ocComposerNavigator.apply", navigatorAction.Action, navigatorAction.Route, navigatorAction.TargetId)
                .ConfigureAwait(false);
            lock (_navigatorActionSync)
            {
                if (_inFlightNavigatorActionVersion == version)
                    _inFlightNavigatorActionVersion = 0;
                if (version > _appliedNavigatorActionVersion)
                    _appliedNavigatorActionVersion = version;
            }
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or InvalidOperationException or TaskCanceledException or OperationCanceledException)
        {
            lock (_navigatorActionSync)
            {
                if (_inFlightNavigatorActionVersion == version)
                    _inFlightNavigatorActionVersion = 0;
            }
            Services?.GetService<ILogger<MiniComposer>>()?.LogWarning(
                ex,
                "Failed to apply navigator action '{Action}'.",
                navigatorAction.Action);
        }
    }

    private void QueueSpeechSegments(string response, bool flush)
    {
        bool startWorker;
        lock (_speechSync)
        {
            if (_disposed || !_speechOn || _duplexVoiceActive)
                return;
            if (response.Length < _speechCursor)
                _speechCursor = 0;
            var start = _speechCursor;
            while (start < response.Length)
            {
                var boundary = FindSpeechBoundary(response, start, flush);
                if (boundary <= start)
                    break;
                _speechQueue.Enqueue(new SpeechSegment(response[start..boundary].Trim(), start, boundary));
                start = boundary;
            }
            _speechCursor = start;
            startWorker = _speechQueue.Count > 0 && !_speechWorkerRunning;
            if (startWorker)
                _speechWorkerRunning = true;
        }

        if (startWorker)
            _ = DrainSpeechQueueAsync();
    }

    private static int FindSpeechBoundary(string text, int start, bool flush)
    {
        for (var i = start; i < text.Length; i++)
        {
            if (text[i] is '.' or '!' or '?' or ';' or ':' or '\n'
                && !IsInsideMarkdownSpan(text, i))
                return i + 1;
            if (i - start >= 240 && !IsInsideMarkdownSpan(text, i))
                return i + 1;
        }
        return flush ? text.Length : start;
    }

    private static bool IsInsideMarkdownSpan(string text, int position)
    {
        var inCode = false;
        var inFencedCode = false;
        var inStrong = false;

        for (var i = 0; i < position; i++)
        {
            if (i + 2 < text.Length && text[i] == '`' && text[i + 1] == '`' && text[i + 2] == '`')
            {
                inFencedCode = !inFencedCode;
                i += 2;
                continue;
            }
            if (inFencedCode)
                continue;
            if (text[i] == '`')
            {
                inCode = !inCode;
                continue;
            }

            if (inCode || i + 1 >= position)
                continue;
            if ((text[i] == '*' && text[i + 1] == '*')
                || (text[i] == '_' && text[i + 1] == '_'))
            {
                inStrong = !inStrong;
                i++;
            }
        }

        return inFencedCode || inCode || inStrong;
    }

    private async Task DrainSpeechQueueAsync()
    {
        try
        {
            while (true)
            {
                SpeechSegment segment;
                lock (_speechSync)
                {
                    if (!_speechOn || _disposed || _speechQueue.Count == 0)
                    {
                        _speechWorkerRunning = false;
                        break;
                    }
                    segment = _speechQueue.Dequeue();
                }

                if (!string.IsNullOrWhiteSpace(segment.Text))
                    await SpeakResponseSegmentAsync(segment).ConfigureAwait(false);
            }
        }
        finally
        {
            bool shouldRestart;
            lock (_speechSync)
            {
                if (_speechOn && !_disposed && _speechQueue.Count > 0)
                {
                    _speechWorkerRunning = true;
                    shouldRestart = true;
                }
                else
                {
                    _speechWorkerRunning = false;
                    shouldRestart = false;
                }
            }

            if (shouldRestart)
            {
                _ = DrainSpeechQueueAsync();
            }
            else if (Session is not null)
            {
                var response = Session.Connection == ComposerConnectionState.Streaming
                    ? Session.StreamingText
                    : Session.Messages.LastOrDefault(message => message.Role == "assistant")?.Text ?? string.Empty;
                TryNotifySpeechResponseCompleted(response);
            }
        }
    }

    private void CancelActiveSpeech(bool clearQueue, bool resetCursor = false)
    {
        lock (_speechSync)
        {
            if (clearQueue)
                _speechQueue.Clear();
            if (resetCursor)
                _speechCursor = 0;
            if (_speechCts is not null)
            {
                try
                { _speechCts.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private async Task SpeakResponseSegmentAsync(SpeechSegment segment)
    {
        var playbackEpoch = 0L;
        using var cts = new CancellationTokenSource();
        CancellationToken token;
        lock (_speechSync)
        {
            if (_disposed || !_speechOn)
                return;
            _speechCts = cts;
            token = cts.Token;
        }
        try
        {
            var speechText = StripMarkdown(segment.Text);
            if (string.IsNullOrWhiteSpace(speechText))
                return;
            var result = await Client.SynthesizeSpeechAsync(
                new SpeechSynthesisRequest(speechText, "af_heart", "en-US", "pcm", Session.SpeechEpoch),
                token).ConfigureAwait(false);
            playbackEpoch = Session.BeginSpeechPlayback();
            _beingSpokenStart = segment.StartCursor;
            _beingSpokenEnd = segment.EndCursor;
            await InvokeAsync(StateHasChanged).ConfigureAwait(false);
            var dotNetReference = _dotNetRef ??= DotNetObjectReference.Create(this);
            await JS.InvokeVoidAsync("ocComposerAudio.playPcm", result.AudioBase64, result.SampleRateHz, result.Channels,
                playbackEpoch, dotNetReference, segment.StartCursor, segment.EndCursor).ConfigureAwait(false);
            if (!Session.TryAcceptTtsAudioChunk(playbackEpoch))
                return;
            _spokenResponseCharacters = Math.Max(_spokenResponseCharacters, segment.EndCursor);
            await InvokeAsync(StateHasChanged).ConfigureAwait(false);
        }
        catch (Exception ex) when (
            ex is InvalidOperationException or
                JSException or
                JSDisconnectedException or
                HttpRequestException or
                TaskCanceledException or
                OperationCanceledException or
                NotSupportedException)
        {
            if (!_disposed && _speechOn && ex is not OperationCanceledException)
            {
                await ToggleSpeechAsync().ConfigureAwait(false);
                _speechError = "Voice output is unavailable. The text response is still available.";
                await InvokeAsync(StateHasChanged).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (_speechSync)
            {
                if (ReferenceEquals(_speechCts, cts))
                    _speechCts = null;
            }
            if (playbackEpoch != 0)
                Session.EndSpeechPlayback(playbackEpoch);
            _beingSpokenStart = -1;
            _beingSpokenEnd = -1;
        }
    }

    [JSInvokable]
    public Task OnSpeechPlaybackStarted(long epoch, int startCharacter, int endCharacter, double durationSeconds) =>
        NotifyClientSpeechEventAsync(epoch, startCharacter, endCharacter, ComposerSpeechPlaybackStage.Started, 0, durationSeconds);

    [JSInvokable]
    public Task OnSpeechPlaybackProgress(long epoch, int startCharacter, int endCharacter, double elapsedSeconds, double durationSeconds) =>
        NotifyClientSpeechEventAsync(epoch, startCharacter, endCharacter, ComposerSpeechPlaybackStage.Progress, elapsedSeconds, durationSeconds);

    [JSInvokable]
    public Task OnSpeechPlaybackEnded(long epoch, int startCharacter, int endCharacter, double durationSeconds) =>
        NotifyClientSpeechEventAsync(epoch, startCharacter, endCharacter, ComposerSpeechPlaybackStage.SegmentCompleted,
            durationSeconds, durationSeconds);

    [JSInvokable]
    public Task OnSpeechPlaybackSynchronizationMeasured(
        long epoch, int startCharacter, int endCharacter, double synchronizationOffsetMilliseconds)
    {
        if (Session is null || !Session.TryAcceptTtsAudioChunk(epoch) ||
            !double.IsFinite(synchronizationOffsetMilliseconds) || synchronizationOffsetMilliseconds < 0 ||
            startCharacter < 0 || endCharacter <= startCharacter)
            return Task.CompletedTask;

        return NotifySpeechPlaybackChangedAsync(new ComposerSpeechPlaybackEvent(
            epoch,
            startCharacter,
            endCharacter,
            ComposerSpeechPlaybackStage.SynchronizationMeasured)
        {
            SynchronizationOffsetMilliseconds = synchronizationOffsetMilliseconds
        });
    }

    private async Task NotifyClientSpeechEventAsync(long epoch, int startCharacter, int endCharacter,
        ComposerSpeechPlaybackStage stage, double elapsedSeconds, double durationSeconds)
    {
        if (Session is null || !Session.TryAcceptTtsAudioChunk(epoch) || !double.IsFinite(elapsedSeconds) ||
            !double.IsFinite(durationSeconds) || elapsedSeconds < 0 || durationSeconds < 0 ||
            startCharacter < 0 || endCharacter < startCharacter)
            return;
        await NotifySpeechPlaybackChangedAsync(new(epoch, startCharacter, endCharacter, stage,
            Math.Min(elapsedSeconds, durationSeconds), durationSeconds)).ConfigureAwait(false);
    }

    private void TryNotifySpeechResponseCompleted(string response)
    {
        if (Session is null || Session.Connection == ComposerConnectionState.Streaming || string.IsNullOrEmpty(response))
            return;
        bool speechPending;
        lock (_speechSync)
        {
            speechPending = _speechOn && (_speechWorkerRunning || _speechQueue.Count != 0 || _speechCursor < response.Length);
        }
        if (speechPending)
            return;

        var completion = (Session.SessionId, Session.Messages.Count, Session.LastSequence);
        if (_lastSpeechResponseCompleted == completion)
            return;
        _lastSpeechResponseCompleted = completion;
        _ = NotifySpeechPlaybackChangedAsync(new(Session.PlaybackEpoch, 0, response.Length,
            ComposerSpeechPlaybackStage.ResponseCompleted));
    }

    private async Task NotifySpeechPlaybackChangedAsync(ComposerSpeechPlaybackEvent playbackEvent)
    {
        if (_disposed)
            return;
        if (Session is not null)
            await Session.PublishSpeechPlaybackChangedAsync(playbackEvent).ConfigureAwait(false);
        if (!SpeechPlaybackChanged.HasDelegate)
            return;
        try
        { await SpeechPlaybackChanged.InvokeAsync(playbackEvent).ConfigureAwait(false); }
        catch (Exception) { }
    }

    private async Task ToggleSpeechAsync()
    {
        bool speechEnabled;
        lock (_speechSync)
        {
            _speechOn = !_speechOn;
            speechEnabled = _speechOn;
            if (!speechEnabled)
            {
                _speechQueue.Clear();
                if (_speechCts is not null)
                {
                    try
                    { _speechCts.Cancel(); }
                    catch (ObjectDisposedException) { }
                }
            }
            else
            {
                _speechCursor = 0;
            }
        }

        if (!speechEnabled)
        {
            if (IsDuplexSpeaking)
            {
                await InterruptContinuousPlaybackAsync().ConfigureAwait(false);
            }
            Session.TriggerBargeIn();
            try
            { await JS.InvokeVoidAsync("ocComposerAudio.stop").ConfigureAwait(false); }
            catch (Exception) { }
            await NotifySpeechPlaybackChangedAsync(new(Session.PlaybackEpoch, Math.Max(_beingSpokenStart, 0),
                Math.Max(_beingSpokenEnd, 0), ComposerSpeechPlaybackStage.Interrupted)).ConfigureAwait(false);
        }
        else
        {
            _speechError = null;
            _spokenResponseCharacters = 0;
            _beingSpokenStart = -1;
            _beingSpokenEnd = -1;
            OnSessionChanged();
        }

        await InvokeAsync(StateHasChanged);
    }

    private async Task OpenSettingsDialogAsync()
    {
        await CloseSettingsMenuAsync();
        var parameters = new DialogParameters<ComposerSettingsDialog>
        {
            { dialog => dialog.SpeechOn, _speechOn },
            { dialog => dialog.MicrophoneOn, _micOn },
            { dialog => dialog.Placement, Placement },
            { dialog => dialog.CloseBehavior, CloseBehavior }
        };
        await DialogService.ShowAsync<ComposerSettingsDialog>("Composer settings", parameters);
    }

    private async Task OnSpeechSwitchChanged(bool value)
    {
        if (_speechOn != value)
            await ToggleSpeechAsync();
        await InvokeAsync(CloseSettingsMenuAsync);
    }

    private async Task OnMicrophoneSwitchChanged(bool value)
    {
        if ((_micOn && !_duplexMuted) != value)
            await ToggleMicrophoneAsync();
        await InvokeAsync(CloseSettingsMenuAsync);
    }

    private Task CloseSettingsMenuAsync() => _settingsMenu?.CloseMenuAsync() ?? Task.CompletedTask;

    private async Task ToggleMicrophoneAsync()
    {
        if (VoiceInputBlocked)
            return;
        if (_duplexVoiceActive)
        {
            await ToggleContinuousMuteAsync().ConfigureAwait(false);
            return;
        }
        _micOn = !_micOn;
        if (!_micOn && _voiceActive)
        {
            _voiceActive = false;
            try
            { await JS.InvokeVoidAsync("ocComposerVoice.stop").ConfigureAwait(false); }
            catch (Exception) { }
        }
        await InvokeAsync(StateHasChanged);
    }

    private void SelectMode(string mode)
    {
        _open = true;
        _openedOnce = true;
        if (mode is not "Ask")
        {
            _draft = $"[{mode}] ";
        }
    }

    private Task OnInputChanged(string? value)
    {
        _draft = value ?? string.Empty;
        StateHasChanged();
        return Task.CompletedTask;
    }

    [JSInvokable]
    public Task OnInteractPositionChanged(double x, double y)
    {
        _ = x;
        _ = y;
        return Task.CompletedTask;
    }

    [JSInvokable]
    public async Task SubmitKeyboardMessage(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > EffectiveMaxLength)
        {
            return;
        }

        _draft = value;
        if (CanSend)
        {
            await SendAsync();
        }
    }

    private async Task OnHandleKeyDown(KeyboardEventArgs e)
    {
        if (e.Key == "Home")
        {
            try
            {
                await JS.InvokeVoidAsync("ocComposerDrag.detach", _handleRef, _panelRef, true).ConfigureAwait(false);
                await JS.InvokeVoidAsync("ocComposerDrag.attach", _handleRef, _panelRef, _dotNetRef).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or JSException or JSDisconnectedException) { }
            return;
        }

        var step = e.Key switch
        {
            "ArrowUp" => (0.0, -24.0),
            "ArrowDown" => (0.0, 24.0),
            "ArrowLeft" => (-24.0, 0.0),
            "ArrowRight" => (24.0, 0.0),
            _ => ((double, double)?)null,
        };
        if (step is not null)
        {
            try
            {
                await JS.InvokeVoidAsync("ocComposerDrag.moveBy", _panelRef, step.Value.Item1, step.Value.Item2).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or JSException or JSDisconnectedException) { }
        }
    }

    private void OpenMode(string mode)
    {
        _open = true;
        _openedOnce = true;
        StateHasChanged();
    }

    private void Toggle()
    {
        _open = !_open;
        _openedOnce = _openedOnce || _open;
    }

    private async Task Close()
    {
        if (CloseBehavior is ComposerCloseBehavior.CancelActiveTask or ComposerCloseBehavior.EndSession)
        {
            await StopSending();
        }

        _open = false;
    }

    private Task UseSuggestion(string suggestion)
    {
        _draft = suggestion;
        return SendAsync();
    }

    private IReadOnlyList<string> EffectiveSuggestions
    {
        get
        {
            if (Suggestions is { Count: > 0 })
                return Suggestions;
            var latestAssistant = Session?.Messages.LastOrDefault(m => m.Role == "assistant")?.Text;
            return ExtractNextStepSuggestions(latestAssistant);
        }
    }

    internal static IReadOnlyList<string> ExtractNextStepSuggestions(string? assistantText)
    {
        if (string.IsNullOrWhiteSpace(assistantText))
            return [];
        var trimmed = assistantText.Trim();
        var results = new List<string>(4);

        // 1. Check for a trailing numbered list after a follow-up question (e.g. "Want me to:\n1. ...\n2. ...")
        var lines = trimmed.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var questionIndex = -1;
        for (var i = lines.Length - 1; i >= Math.Max(0, lines.Length - 8); i--)
        {
            var l = lines[i].Trim();
            if (l.EndsWith(':') && (l.Contains("want me to", StringComparison.OrdinalIgnoreCase) ||
                l.Contains("would you like", StringComparison.OrdinalIgnoreCase) ||
                l.Contains("next", StringComparison.OrdinalIgnoreCase)))
            {
                questionIndex = i;
                break;
            }
        }
        if (questionIndex >= 0)
        {
            for (var i = questionIndex + 1; i < lines.Length && results.Count < 4; i++)
            {
                var m = System.Text.RegularExpressions.Regex.Match(lines[i].Trim(), @"^(?:\d+[.)]|[-*])\s+(.+)$");
                if (!m.Success)
                    continue;
                var candidate = CleanChipText(m.Groups[1].Value);
                if (candidate.Length is >= 3 and <= 80 && !results.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                    results.Add(candidate);
            }
            if (results.Count >= 2)
                return results;
            results.Clear();
        }

        // 2. Check the final paragraph/sentence for "Want me to <verb> A [next], or B?"
        var lastParagraph = lines.LastOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim() ?? string.Empty;
        var offerMatch = System.Text.RegularExpressions.Regex.Match(
            lastParagraph,
            @"(?i)(?:want me to|would you like(?: me)? to|should (?:i|we)|ready to)\s+(open|show|walk(?: you)? through|explore|jump to|cover|set up|configure|try)\s+(.+?)\?\s*$");
        if (offerMatch.Success)
        {
            var verb = char.ToUpperInvariant(offerMatch.Groups[1].Value[0]) + offerMatch.Groups[1].Value[1..].ToLowerInvariant();
            if (verb.StartsWith("Walk", StringComparison.OrdinalIgnoreCase))
                verb = "Walk through";
            var rawChoices = offerMatch.Groups[2].Value;
            var parts = System.Text.RegularExpressions.Regex.Split(rawChoices, @"(?i)(?:,\s*or\s+|\s+next,\s*or\s+|\s+or\s+|,\s+)");
            foreach (var part in parts)
            {
                var cleaned = CleanChipText(part);
                cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"(?i)\s+(?:next|first)$", "").Trim();
                if (cleaned.Length is < 2 or > 65)
                    continue;
                var label = cleaned.StartsWith(verb, StringComparison.OrdinalIgnoreCase) ? cleaned : $"{verb} {cleaned}";
                if (label.Length <= 80 && !results.Contains(label, StringComparer.OrdinalIgnoreCase))
                    results.Add(label);
                if (results.Count >= 4)
                    break;
            }
            if (results.Count >= 2)
                return results;
        }

        return [];
    }

    private static string CleanChipText(string value)
    {
        var cleaned = value.Replace("**", "", StringComparison.Ordinal)
            .Replace("`", "", StringComparison.Ordinal)
            .Trim();
        cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"\s+", " ");
        return cleaned.TrimEnd('?', '.', ',', ';');
    }

    private Task HandleInput(ChangeEventArgs args)
    {
        _ = args;
        return AutosizeAsync();
    }

    /// <summary>
    /// Managed fallback for Enter-to-send when the JS bridge is unavailable.
    /// Contract: the JS bridge (<c>composer-input.js</c>) owns plain-Enter. It
    /// ignores IME composition (isComposing / keyCode 229), held-key repeats,
    /// and modified keys. Blazor's <see cref="KeyboardEventArgs"/> exposes no
    /// composition state in .NET 8, so this fallback must never submit on
    /// plain Enter (it cannot tell IME confirm-Enter apart from send-Enter).
    /// It submits only on the explicit Ctrl+Enter / Meta+Enter shortcut
    /// without Shift/Alt and without repeat; everything else is left to the
    /// JS bridge (or to <see cref="SubmitFromJs"/>).
    /// </summary>
    private async Task HandleKeyDown(KeyboardEventArgs args)
    {
        if (args.Key is not ("Enter" or "NumpadEnter"))
        {
            return;
        }

        if (args.Repeat || args.ShiftKey || args.AltKey)
        {
            return;
        }

        await SendAsync().ConfigureAwait(false);
    }

    /// <summary>Invoked by the JS Enter bridge; carries the same idempotency guard.</summary>
    [JSInvokable]
    public Task SubmitFromJs() => SendAsync();

    private async Task SendAsync()
    {
        // Idempotency: collapse double-submits, held Enter, and overlapping sends.
        if (_sending || IsLoading)
        {
            return;
        }

        var text = _draft.Trim();
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        if (text.Length > EffectiveMaxLength)
        {
            text = text[..EffectiveMaxLength];
        }

        var session = Session ?? throw new InvalidOperationException("MiniComposer requires a composer session.");
        _sending = true;
        _activeTaskId = null;
        _stopRequested = false;
        var sendCts = new CancellationTokenSource();
        _sendCts = sendCts;
        var token = sendCts.Token;
        var draftCleared = false;
        var sendStarted = false;

        try
        {
            await InvokeAsync(StateHasChanged);
            if (string.IsNullOrWhiteSpace(session.SessionId))
            {
                // An explicit send can retry a previously failed session creation.
                if (_sessionCreationFailed)
                {
                    _sessionCreationFailed = false;
                    _sessionCreationTask = null;
                }

                await EnsureSessionAsync().WaitAsync(token);

                if (string.IsNullOrWhiteSpace(session.SessionId))
                    return;
            }

            token.ThrowIfCancellationRequested();
            if (Client is IRealtimeOpenConnectClient)
                await WaitForConnectionAsync(session, session.SessionId!, token);
            CancelActiveSpeech(clearQueue: true, resetCursor: true);
            _spokenResponseCharacters = 0;
            _speechDisplayText = string.Empty;
            _beingSpokenStart = -1;
            _beingSpokenEnd = -1;
            var sessionId = session.SessionId;
            if (!string.Equals(_pendingSubmissionDraft, text, StringComparison.Ordinal) ||
                !string.Equals(_pendingSubmissionSessionId, sessionId, StringComparison.Ordinal) ||
                _pendingIdempotencyKey is null ||
                _pendingTaskId is null)
            {
                _pendingSubmissionDraft = text;
                _pendingSubmissionSessionId = sessionId;
                _pendingIdempotencyKey = Guid.NewGuid().ToString("N");
                _pendingTaskId = Guid.NewGuid().ToString("N");
                _pendingSubmissionDisplayed = false;
            }

            _draft = string.Empty;
            draftCleared = true;
            _inputRenderKey++;
            await InvokeAsync(StateHasChanged).ConfigureAwait(true);
            await ClearInputAsync().ConfigureAwait(true);
            await AutosizeAsync();
            token.ThrowIfCancellationRequested();
            if (_pendingSubmissionDisplayed)
                session.ResumeSend();
            else
            {
                session.BeginTrackedSend(text);
                _pendingSubmissionDisplayed = true;
            }
            sendStarted = true;
            token.ThrowIfCancellationRequested();
            _admissionInFlight = true;
            TaskRecord admitted;
            try
            {
                admitted = await Client.CreateMiniComposerTaskAsync(
                    new CreateTaskRequest(_pendingTaskId, _pendingIdempotencyKey, text, sessionId)
                    {
                        ClientConnectionId = session.ConnectionId
                    },
                    token);
            }
            finally
            {
                _admissionInFlight = false;
            }
            if (!string.Equals(session.SessionId, sessionId, StringComparison.Ordinal))
                return;
            _activeTaskId = admitted.Id;
            session.BindTrackedTask(admitted.Id, sessionId, admitted.State);
            ClearPendingSubmissionIdentity();
            if (_stopRequested && admitted.State is not (AgentRunState.Completed or AgentRunState.Cancelled or AgentRunState.Failed))
                await CancelAdmittedTaskAsync(admitted.Id);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (draftCleared && string.IsNullOrEmpty(_draft))
            {
                _draft = text;
                _inputRenderKey++;
            }
            if (sendStarted)
                await InvokeAsync(session.CancelStreaming).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            // Keep the user's message available for a deliberate retry. In
            // particular, never turn a failed session-bound send into a
            // detached task by clearing or replacing the current session.
            if (draftCleared && string.IsNullOrEmpty(_draft))
            {
                _draft = text;
                _inputRenderKey++;
            }
            await InvokeAsync(() => session.MarkError(FriendlyError(ex))).ConfigureAwait(true);
        }
        finally
        {
            _sending = false;
            if (ReferenceEquals(_sendCts, sendCts))
                _sendCts = null;
            sendCts.Dispose();
            await InvokeAsync(StateHasChanged).ConfigureAwait(true);
        }
    }

    private void ClearPendingSubmissionIdentity()
    {
        _pendingIdempotencyKey = null;
        _pendingTaskId = null;
        _pendingSubmissionDraft = null;
        _pendingSubmissionSessionId = null;
        _pendingSubmissionDisplayed = false;
    }

    private static async Task WaitForConnectionAsync(ComposerSession session, string sessionId, CancellationToken cancellationToken)
    {
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnChanged()
        {
            if (!string.Equals(session.SessionId, sessionId, StringComparison.Ordinal) ||
                !string.IsNullOrWhiteSpace(session.ConnectionId))
                changed.TrySetResult();
        }

        session.Changed += OnChanged;
        try
        {
            OnChanged();
            await changed.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            if (!string.Equals(session.SessionId, sessionId, StringComparison.Ordinal))
                throw new InvalidOperationException("The active session changed while connecting.");
        }
        finally
        {
            session.Changed -= OnChanged;
        }
    }

    [JSInvokable]
    public async Task OnVoicePartial(string text, long speechEpoch)
    {
        if (Session.UpdateLiveHypothesis(text, speechEpoch))
            await InvokeAsync(StateHasChanged).ConfigureAwait(false);
    }

    [JSInvokable]
    public async Task OnVoiceFinal(string text, long speechEpoch)
    {
        if (!Session.CommitLiveTranscript(text, speechEpoch))
            return;
        _voiceActive = false;
        _draft = string.Empty;
        _inputRenderKey++;
        await AutosizeAsync().ConfigureAwait(false);
        await InvokeAsync(StateHasChanged).ConfigureAwait(false);
    }

    [JSInvokable]
    public Task OnVoiceError(string message)
    {
        _voiceActive = false;
        _micOn = false;
        Session.FailLiveListening(message);
        return InvokeAsync(StateHasChanged);
    }

    [JSInvokable]
    public Task OnVoiceStopped()
    {
        _voiceActive = false;
        return InvokeAsync(StateHasChanged);
    }

    [JSInvokable]
    public Task OnDuplexVoiceStateChanged(string status, long speechEpoch, string? detail = null)
    {
        if (_disposed || string.IsNullOrWhiteSpace(status))
            return Task.CompletedTask;

        var normalized = status.Trim().ToLowerInvariant();
        if (string.Equals(_duplexStatus, normalized, StringComparison.Ordinal) && string.IsNullOrWhiteSpace(detail))
            return Task.CompletedTask;

        _duplexStatus = normalized;
        _duplexMuted = string.Equals(normalized, "muted", StringComparison.Ordinal);
        _duplexError = null;
        Session?.UpdateContinuousVoiceStatus(normalized, speechEpoch);
        return InvokeAsync(StateHasChanged);
    }

    [JSInvokable]
    public async Task OnDuplexVoiceFinal(string text, long speechEpoch)
    {
        if (_disposed || Session is null)
            return;

        if (!Session.CommitContinuousVoiceTranscript(text, speechEpoch))
            return;

        _duplexStatus = "thinking";
        _draft = string.Empty;
        _inputRenderKey++;
        await AutosizeAsync().ConfigureAwait(false);
        await InvokeAsync(StateHasChanged).ConfigureAwait(false);
    }

    [JSInvokable]
    public Task OnDuplexVoiceError(string message)
    {
        _duplexVoiceActive = false;
        _duplexMuted = false;
        _duplexStatus = "unavailable";
        _micOn = false;
        _duplexError = string.IsNullOrWhiteSpace(message)
            ? "Live voice is unavailable. Text input remains available."
            : message;
        Session?.FailContinuousVoiceSession(_duplexError);
        return InvokeAsync(StateHasChanged);
    }

    [JSInvokable]
    public Task OnDuplexVoiceStopped()
    {
        _duplexVoiceActive = false;
        _duplexMuted = false;
        _duplexStatus = null;
        _micOn = false;
        Session?.StopContinuousVoiceSession();
        return InvokeAsync(StateHasChanged);
    }

    private async Task ToggleContinuousVoiceAsync()
    {
        if (_voiceTicketPending)
        { CancelPendingVoiceTicket(); return; }
        if (VoiceInputBlocked)
            return;

        if (_duplexVoiceActive)
        {
            await StopContinuousVoiceAsync().ConfigureAwait(false);
            return;
        }

        _duplexError = null;
        if (string.IsNullOrWhiteSpace(Session.SessionId))
        {
            try
            {
                var created = await Client.CreateSessionAsync().ConfigureAwait(false);
                Session.AttachSession(created.Id.Value.ToString());
            }
            catch (Exception ex)
            {
                _duplexStatus = "unavailable";
                _duplexError = FriendlyError(ex);
                Session.FailContinuousVoiceSession(_duplexError);
                await InvokeAsync(StateHasChanged).ConfigureAwait(false);
                return;
            }
        }

        var epoch = Session.StartContinuousVoiceSession(permissionGranted: true);
        if (Session.MicrophoneState == ComposerMicrophoneState.Failed)
            return;

        try
        {
            if (Client is IRealtimeOpenConnectClient)
                await WaitForConnectionAsync(Session, Session.SessionId!, CancellationToken.None).ConfigureAwait(false);

            _dotNetRef ??= DotNetObjectReference.Create(this);
            _voiceTicketPending = true;
            string? ticket;
            try
            { ticket = await GetVoiceConnectionTicketAsync(Session.SessionId!).ConfigureAwait(false); }
            finally { _voiceTicketPending = false; }
            if (_voiceTicketCancelled)
            { _voiceTicketCancelled = false; Session.StopContinuousVoiceSession(); return; }
            if (_disposed || !Session.IsContinuousVoiceActive || Session.SpeechEpoch != epoch || VoiceInputBlocked)
                return;
            await JS.InvokeVoidAsync(
                "ocComposerVoice.startDuplex",
                _dotNetRef,
                Session.SessionId,
                epoch,
                VoiceEndpoint,
                ticket,
                Session.ConnectionId).ConfigureAwait(false);

            if (VoiceInputBlocked)
            {
                await JS.InvokeVoidAsync("ocComposerVoice.stopSession", false, "availability_lost").ConfigureAwait(false);
                return;
            }

            _duplexVoiceActive = true;
            _duplexMuted = false;
            _duplexStatus = "listening";
            _micOn = true;
            await InvokeAsync(StateHasChanged).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (OperationCanceledException) when (_voiceTicketCancelled)
        {
            _voiceTicketCancelled = false;
            _micOn = false;
            Session.StopContinuousVoiceSession();
            await InvokeAsync(StateHasChanged).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or JSDisconnectedException or TimeoutException or UnauthorizedAccessException or OperationCanceledException)
        {
            _duplexVoiceActive = false;
            _duplexMuted = false;
            _duplexStatus = "unavailable";
            _micOn = false;
            _duplexError = DescribeVoiceFailure(ex);
            Session.FailContinuousVoiceSession(_duplexError);
            await InvokeAsync(StateHasChanged).ConfigureAwait(false);
        }
    }

    private async Task ToggleContinuousMuteAsync()
    {
        if (!_duplexVoiceActive)
            return;

        var nextMuted = !_duplexMuted;
        _duplexMuted = nextMuted;
        _duplexStatus = nextMuted ? "muted" : "listening";
        Session?.UpdateContinuousVoiceStatus(_duplexStatus, Session.SpeechEpoch);
        try
        {
            await JS.InvokeVoidAsync("ocComposerVoice.setMuted", nextMuted).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or JSDisconnectedException) { }
        await InvokeAsync(StateHasChanged).ConfigureAwait(false);
    }

    private async Task InterruptContinuousPlaybackAsync()
    {
        if (!_duplexVoiceActive)
            return;

        _duplexStatus = _duplexMuted ? "muted" : "listening";
        Session?.TriggerBargeIn();
        Session?.UpdateContinuousVoiceStatus(_duplexStatus, Session.SpeechEpoch);
        try
        {
            await JS.InvokeVoidAsync("ocComposerVoice.interruptPlayback", "manual_interrupt").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or JSDisconnectedException) { }
        await InvokeAsync(StateHasChanged).ConfigureAwait(false);
    }

    private async Task StopContinuousVoiceAsync()
    {
        if (!_duplexVoiceActive && Session?.IsContinuousVoiceActive != true)
            return;

        _duplexVoiceActive = false;
        _duplexMuted = false;
        _duplexStatus = null;
        _micOn = false;
        try
        {
            await JS.InvokeVoidAsync("ocComposerVoice.stopSession", false, "user_stopped").ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or JSDisconnectedException) { }
        Session?.StopContinuousVoiceSession();
        await InvokeAsync(StateHasChanged).ConfigureAwait(false);
    }

    private static string DescribeVoiceFailure(Exception ex)
    {
        var message = ex.Message ?? string.Empty;
        if (message.Contains("NotAllowedError", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("PermissionDenied", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("permission denied", StringComparison.OrdinalIgnoreCase))
        {
            return "Microphone permission was denied. Text input remains available.";
        }

        if (message.Contains("NotFoundError", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("DevicesNotFound", StringComparison.OrdinalIgnoreCase))
        {
            return "No microphone was found on this device. Text input remains available.";
        }

        return "Live voice is unavailable. Text input remains available.";
    }

    private async Task ToggleVoiceAsync()
    {
        if (_voiceTicketPending)
        { CancelPendingVoiceTicket(); return; }
        if (EnableContinuousVoice)
        {
            await ToggleContinuousVoiceAsync().ConfigureAwait(false);
            return;
        }

        if (VoiceInputBlocked)
            return;
        if (!_voiceActive && !_micOn)
        {
            _micOn = true;
        }

        if (_voiceActive)
        {
            _voiceActive = false;
            try
            { await JS.InvokeVoidAsync("ocComposerVoice.stop").ConfigureAwait(false); }
            catch (Exception) { }
            return;
        }

        if (string.IsNullOrWhiteSpace(Session.SessionId))
        {
            try
            {
                var created = await Client.CreateSessionAsync().ConfigureAwait(false);
                Session.AttachSession(created.Id.Value.ToString());
            }
            catch (Exception ex)
            {
                Session.MarkError(FriendlyError(ex));
                return;
            }
        }

        var epoch = Session.StartLiveListening(permissionGranted: true);
        if (Session.MicrophoneState == ComposerMicrophoneState.Failed)
            return;
        try
        {
            if (Client is IRealtimeOpenConnectClient)
                await WaitForConnectionAsync(Session, Session.SessionId!, CancellationToken.None).ConfigureAwait(false);
            _voiceTicketPending = true;
            string? ticket;
            try
            { ticket = await GetVoiceConnectionTicketAsync(Session.SessionId!).ConfigureAwait(false); }
            finally { _voiceTicketPending = false; }
            if (_voiceTicketCancelled)
            { _voiceTicketCancelled = false; _micOn = false; Session.CancelLiveListening(); return; }
            if (_disposed || !_micOn || Session.SpeechEpoch != epoch || VoiceInputBlocked)
                return;
            await JS.InvokeVoidAsync("ocComposerVoice.start", _dotNetRef, Session.SessionId, epoch, VoiceEndpoint, ticket, Session.ConnectionId).ConfigureAwait(false);
            if (!_micOn || VoiceInputBlocked)
            {
                await JS.InvokeVoidAsync("ocComposerVoice.abort").ConfigureAwait(false);
                return;
            }
            _voiceActive = _micOn && Session.MicrophoneState == ComposerMicrophoneState.ListeningLive;
        }
        catch (OperationCanceledException) when (_disposed) { }
        catch (OperationCanceledException) when (_voiceTicketCancelled)
        {
            _voiceTicketCancelled = false;
            _micOn = false;
            Session.CancelLiveListening();
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or JSDisconnectedException or TimeoutException or UnauthorizedAccessException or OperationCanceledException)
        {
            _voiceActive = false;
            _micOn = false;
            Session.FailLiveListening("Microphone access or voice transcription is unavailable. Text input remains available.");
        }
    }

    private async Task StopSending()
    {
        if (IsDuplexSpeaking)
        {
            await InterruptContinuousPlaybackAsync().ConfigureAwait(false);
        }
        if (_admissionInFlight)
        {
            // Wait for the admission response so cancellation targets the server-issued task ID.
            _stopRequested = true;
            return;
        }
        if (_activeTaskId is { } taskId)
        {
            await CancelAdmittedTaskAsync(taskId);
            return;
        }
        try
        {
            _sendCts?.Cancel();
        }
        catch (ObjectDisposedException) { }

        Session?.CancelStreaming();
    }

    private async Task CancelAdmittedTaskAsync(TaskId taskId)
    {
        if (!_cancellingTaskIds.Add(taskId))
            return;
        try
        {
            var result = await Client.CancelTaskAsync(taskId);
            if (_activeTaskId == taskId && result.State == AgentRunState.Cancelled)
                Session?.CancelStreaming();
        }
        catch (Exception)
        {
            if (_activeTaskId == taskId)
                Session?.ReportError("Could not stop the reply. Please try again.");
        }
        finally
        {
            _cancellingTaskIds.Remove(taskId);
        }
    }

    private async Task Retry()
    {
        Session?.DismissError();
        Provider?.Reconnect();
        if (Session is null || !string.IsNullOrWhiteSpace(Session.SessionId) || !_sessionCreationFailed)
            return;

        _sessionCreationFailed = false;
        _sessionCreationTask = null;
        try
        { await EnsureSessionAsync(); }
        catch (Exception ex) { Session.MarkError(FriendlyError(ex)); }
    }

    private Task EnsureSessionAsync()
    {
        if (!string.IsNullOrWhiteSpace(Session.SessionId))
            return Task.CompletedTask;
        if (_sessionCreationFailed)
            return Task.CompletedTask;
        if (_sessionCreationTask is { IsCompleted: false } pendingCreation)
            return pendingCreation;
        return _sessionCreationTask ??= CreateSessionAsync();
    }

    private async Task CreateSessionAsync()
    {
        try
        {
            var created = await Client.CreateSessionAsync().ConfigureAwait(false);
            await InvokeAsync(() =>
            {
                if (string.IsNullOrWhiteSpace(Session.SessionId))
                    Session.AttachSession(created.Id.Value.ToString());
            });
        }
        catch
        {
            // A completed failed task remains cached until an explicit action
            // (Send or Retry) retries, so each render cannot recreate the same failure.
            _sessionCreationFailed = true;
            throw;
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // Server prerendering has no JS interop: only attach once interactive.
        if ((_open || IsAttached) && !_disposed)
        {
            try
            {
                await EnsureSessionAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await InvokeAsync(() => Session.MarkError(FriendlyError(ex)));
            }
            await AttachJsAsync().ConfigureAwait(false);
            await AutosizeAsync().ConfigureAwait(false);

            if (_open && _openedOnce)
            {
                try
                {
                    await JS.InvokeVoidAsync("ocComposerInput.focus", _panelRef).ConfigureAwait(false);
                }
                catch (Exception)
                {
                }
            }
        }
        else if (!_open && !IsAttached)
        {
            await DetachJsAsync(dragOnly: true).ConfigureAwait(false);
        }

        await base.OnAfterRenderAsync(firstRender).ConfigureAwait(false);
    }

    private async Task AttachJsAsync()
    {
        try
        {
            if (!_dragAttached && !IsAttached)
            {
                _dotNetRef ??= DotNetObjectReference.Create(this);
                await JS.InvokeVoidAsync("ocComposerDrag.attach", _handleRef, _panelRef, _dotNetRef).ConfigureAwait(false);
                _dragAttached = true;
            }

            if (!_enterAttached)
            {
                _dotNetRef ??= DotNetObjectReference.Create(this);
                await JS.InvokeVoidAsync("ocComposerInput.attachEnter", _panelRef, _dotNetRef).ConfigureAwait(false);
                _enterAttached = true;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or JSException or JSDisconnectedException)
        {
            // Prerendering or missing JS: managed fallback keeps text working.
        }
    }

    private async Task ClearInputAsync()
    {
        try
        {
            await JS.InvokeVoidAsync("ocComposerInput.clear", _panelRef).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JSException or JSDisconnectedException)
        {
        }
    }

    private async Task AutosizeAsync()
    {
        try
        {
            await JS.InvokeVoidAsync("ocComposerInput.autosize", _panelRef).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JSException or JSDisconnectedException)
        {
        }
    }

    private async Task DetachJsAsync(bool dragOnly)
    {
        try
        {
            if (_dragAttached)
            {
                await JS.InvokeVoidAsync("ocComposerDrag.detach", _handleRef).ConfigureAwait(false);
                _dragAttached = false;
            }

            if (!dragOnly && _enterAttached)
            {
                await JS.InvokeVoidAsync("ocComposerInput.detach", _panelRef).ConfigureAwait(false);
                _enterAttached = false;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or JSException or JSDisconnectedException)
        {
        }
    }

    private static string FriendlyError(Exception ex) => ex switch
    {
        OpenConnectClientException { StatusCodeValue: 400 } => "Your message could not be submitted. Check it and try again.",
        OpenConnectClientException { StatusCodeValue: 403 } => "You don't have access to submit a message in this conversation.",
        OpenConnectClientException { StatusCodeValue: 404 } => "This conversation is no longer available. Reopen it before trying again.",
        OpenConnectClientException { StatusCodeValue: 409 } => "This message conflicts with a request already in progress. Wait a moment, then try again.",
        OpenConnectClientException { StatusCodeValue: 503 } => "The assistant is at capacity. Your draft is saved; try again shortly.",
        OpenConnectClientException => "The assistant could not accept your message. Your draft is saved; try again.",
        TimeoutException => "The assistant is still connecting. Your draft is saved; try again shortly.",
        HttpRequestException => "Could not reach the assistant service. Check your connection and retry.",
        _ => "Something went wrong sending your message. Try again.",
    };

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Session!.Changed -= OnSessionChanged;
        CancelActiveSpeech(clearQueue: true);
        try
        {
            _sendCts?.Cancel();
            _planningAckCts?.Cancel();
            _voiceTicketCts?.Cancel();
        }
        catch (ObjectDisposedException) { }

        _sendCts?.Dispose();
        _planningAckCts?.Dispose();

        if (_duplexVoiceActive || _voiceActive)
        {
            var wasDuplex = _duplexVoiceActive;
            _duplexVoiceActive = false;
            _duplexMuted = false;
            _duplexStatus = null;
            _voiceActive = false;
            _micOn = false;
            try
            {
                if (wasDuplex)
                    await JS.InvokeVoidAsync("ocComposerVoice.stopSession", false, "disposed").ConfigureAwait(false);
                else
                    await JS.InvokeVoidAsync("ocComposerVoice.abort").ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is InvalidOperationException or JSException or JSDisconnectedException) { }
            Session?.DisposeVoiceState();
        }

        await DetachJsAsync(dragOnly: false).ConfigureAwait(false);
        _dotNetRef?.Dispose();
        GC.SuppressFinalize(this);
    }
}
