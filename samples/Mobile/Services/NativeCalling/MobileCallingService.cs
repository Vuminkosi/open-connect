using System.Net.Http.Headers;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Abstractions.Speech;
using OpenConnect.Client;
using OpenConnect.Client.Messaging;
using OpenConnect.Components.Contracts.Messaging;

namespace OpenConnect.Samples.Mobile.Services.NativeCalling;

/// <summary>
/// Native calling, microphone permission, and <c>openconnect.voice.v2</c> session coordinator.
/// Never activates the microphone before explicit user action + runtime permission,
/// fences all callbacks by profile epoch, and tears down cleanly on backgrounding or profile revocation.
/// </summary>
public interface IMobileCallingService : IAsyncDisposable
{
    bool HasMicrophonePermission { get; }
    bool IsCallActive { get; }
    bool IsMuted { get; }
    string StatusMessage { get; }
    string LiveTranscript { get; }
    MessagingActiveCall? ActiveCall { get; }
    IMauiAudioCaptureService AudioCapture { get; }
    INativeVoiceAudioAdapter NativeAudio { get; }

    event Action? StateChanged;

    ValueTask<bool> EnsureMicrophonePermissionAsync(CancellationToken cancellationToken = default);
    Task<bool> StartVoiceCallAsync(string counterpartyDisplayName, string? conversationId = null, CancellationToken cancellationToken = default);
    void ToggleMute();
    Task TriggerBargeInAsync(CancellationToken cancellationToken = default);
    ValueTask EndCallAsync(CancellationToken cancellationToken = default);
    Task HandleAppBackgroundedAsync();
}

public sealed class MobileCallingService : IMobileCallingService
{
    private readonly IMauiAudioCaptureService _audioCapture;
    private readonly INativeVoiceAudioAdapter _nativeAudio;
    private readonly IMessagingProfileManager _profileManager;
    private readonly IOpenConnectMessagingClient _messagingClient;
    private readonly SemaphoreSlim _callGate = new(1, 1);

    private CancellationTokenSource? _callCts;
    private IRealtimeVoiceSession? _voiceSession;
    private HttpClient? _voiceHttpClient;
    private Task? _eventReaderTask;
    private long _boundEpoch;
    private string? _boundProfileId;
    private MessagingActiveCall? _activeCall;
    private string _statusMessage = "Idle. Microphone stays off until you explicitly start or accept a call.";
    private string _liveTranscript = string.Empty;

    public MobileCallingService(
        IMauiAudioCaptureService audioCapture,
        INativeVoiceAudioAdapter nativeAudio,
        IMessagingProfileManager profileManager,
        IOpenConnectMessagingClient messagingClient)
    {
        _audioCapture = audioCapture ?? throw new ArgumentNullException(nameof(audioCapture));
        _nativeAudio = nativeAudio ?? throw new ArgumentNullException(nameof(nativeAudio));
        _profileManager = profileManager ?? throw new ArgumentNullException(nameof(profileManager));
        _messagingClient = messagingClient ?? throw new ArgumentNullException(nameof(messagingClient));

        _profileManager.ActiveProfileChanged += OnActiveProfileChanged;
        _nativeAudio.LifecycleNotice += OnNativeAudioNotice;
    }

    public bool HasMicrophonePermission { get; private set; }
    public bool IsCallActive => _activeCall is not null;
    public bool IsMuted => _nativeAudio.IsMuted;
    public string StatusMessage => _statusMessage;
    public string LiveTranscript => _liveTranscript;
    public MessagingActiveCall? ActiveCall => _activeCall;
    public IMauiAudioCaptureService AudioCapture => _audioCapture;
    public INativeVoiceAudioAdapter NativeAudio => _nativeAudio;

    public event Action? StateChanged;

    public async ValueTask<bool> EnsureMicrophonePermissionAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var status = await Permissions.CheckStatusAsync<Permissions.Microphone>().ConfigureAwait(false);
        if (status != PermissionStatus.Granted)
        {
            status = await Permissions.RequestAsync<Permissions.Microphone>().ConfigureAwait(false);
        }

        HasMicrophonePermission = status == PermissionStatus.Granted;
        NotifyChanged();
        return HasMicrophonePermission;
    }

    public async Task<bool> StartVoiceCallAsync(
        string counterpartyDisplayName,
        string? conversationId = null,
        CancellationToken cancellationToken = default)
    {
        await _callGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var profile = _profileManager.ActiveProfile;
            if (profile is not { State: MessagingProfileState.Active })
            {
                _statusMessage = "Activate or pair a company profile before starting a voice call.";
                NotifyChanged();
                return false;
            }

            var permissionGranted = await EnsureMicrophonePermissionAsync(cancellationToken).ConfigureAwait(false);
            if (!permissionGranted)
            {
                _statusMessage = "Microphone permission denied. Voice capture was not started.";
                NotifyChanged();
                return false;
            }

            await EndCallUnsafeAsync("replaced by new call").ConfigureAwait(false);

            var epoch = _profileManager.CurrentEpoch;
            var profileId = profile.Identity.ProfileId;
            _boundEpoch = epoch;
            _boundProfileId = profileId;

            _callCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _profileManager.ActiveProfileCancellationToken);
            var ct = _callCts.Token;

            var accessToken = await _profileManager.GetValidAccessTokenAsync(
                profileId,
                (identity, refreshToken, tokenCt) => _messagingClient.RefreshTokenAsync(identity, refreshToken, tokenCt),
                cancellationToken: ct).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(accessToken) || !_profileManager.IsCurrentEpoch(epoch, profileId))
            {
                _statusMessage = "Session token unavailable or profile changed before call connected.";
                NotifyChanged();
                return false;
            }

            var scopedHttp = _profileManager.CreateScopedHttpClient(profile.Identity);
            scopedHttp.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            _voiceHttpClient = scopedHttp;

            var openConnectClient = new OpenConnectClient(
                scopedHttp,
                Microsoft.Extensions.Options.Options.Create(new OpenConnectClientOptions
                {
                    ApiBaseAddress = profile.Identity.BaseGatewayUrl,
                    WebSocketAddress = profile.Identity.BaseGatewayUrl
                }));

            var sessionId = new SessionId(Ulid.NewUlid());
            var voiceOptions = new VoiceDuplexSessionOptions(
                InputSampleRateHz: _nativeAudio.SampleRateHz,
                OutputSampleRateHz: _nativeAudio.SampleRateHz,
                Channels: 1);

            _statusMessage = "Connecting to openconnect.voice.v2…";
            NotifyChanged();

            _voiceSession = await openConnectClient.ConnectVoiceSessionAsync(sessionId, voiceOptions, ct).ConfigureAwait(false);

            _activeCall = new MessagingActiveCall(
                CallId: sessionId.Value.ToString(),
                ConversationId: conversationId ?? sessionId.Value.ToString(),
                CounterpartyDisplayName: string.IsNullOrWhiteSpace(counterpartyDisplayName) ? profile.CompanyDisplayName : counterpartyDisplayName.Trim(),
                StateLabel: "Connected (24 kHz PCM16LE)",
                MediaSecurityMode: MessagingCallSecurityKind.TransportOnly,
                IsMuted: false,
                IsCounterpartySpeaking: false,
                StartedAtUtc: DateTimeOffset.UtcNow);

            _liveTranscript = string.Empty;
            _nativeAudio.IsMuted = false;
            _profileManager.SetActiveCallState(true, EndCallAsync);

            _eventReaderTask = Task.Run(() => ReadVoiceEventsAsync(_voiceSession, epoch, profileId, ct), CancellationToken.None);

            await _nativeAudio.StartCaptureAsync(async (pcm, frameCt) =>
            {
                if (!_profileManager.IsCurrentEpoch(epoch, profileId))
                {
                    return;
                }

                var session = _voiceSession;
                if (session is not null)
                {
                    await session.SendAudioAsync(pcm, frameCt).ConfigureAwait(false);
                }
            }, ct).ConfigureAwait(false);

            _statusMessage = _nativeAudio.IsPlatformSupported
                ? "Live full-duplex voice call active (Android AudioRecord + AudioTrack)."
                : "Voice WebSocket session connected (native Android audio capture unavailable on this host).";
            NotifyChanged();
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await EndCallUnsafeAsync($"connection failed: {ex.Message}").ConfigureAwait(false);
            _statusMessage = $"Unable to start voice call: {ex.Message}";
            NotifyChanged();
            return false;
        }
        finally
        {
            _callGate.Release();
        }
    }

    public void ToggleMute()
    {
        if (_activeCall is null)
        {
            return;
        }

        var nextMuted = !_nativeAudio.IsMuted;
        _nativeAudio.IsMuted = nextMuted;
        _activeCall = _activeCall with { IsMuted = nextMuted };
        _statusMessage = nextMuted ? "Microphone muted." : "Microphone active.";
        NotifyChanged();
    }

    public async Task TriggerBargeInAsync(CancellationToken cancellationToken = default)
    {
        if (_activeCall is null || _voiceSession is null)
        {
            return;
        }

        await _nativeAudio.InterruptPlaybackAsync(cancellationToken).ConfigureAwait(false);
        await _voiceSession.InterruptAsync(
            new VoiceInterruptRequest(
                RequestId: Ulid.NewUlid().ToString(),
                PlayedSamples: _nativeAudio.PlayedSampleCount,
                Reason: "user_barge_in"),
            cancellationToken).ConfigureAwait(false);
        _activeCall = _activeCall with { IsCounterpartySpeaking = false };
        _statusMessage = "Interrupted assistant playback (barge-in).";
        NotifyChanged();
    }

    public async ValueTask EndCallAsync(CancellationToken cancellationToken = default)
    {
        await _callGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await EndCallUnsafeAsync("ended by user").ConfigureAwait(false);
        }
        finally
        {
            _callGate.Release();
        }
    }

    public async Task HandleAppBackgroundedAsync()
    {
        await _callGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_activeCall is not null)
            {
                await EndCallUnsafeAsync("app moved to background").ConfigureAwait(false);
            }
        }
        finally
        {
            _callGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _profileManager.ActiveProfileChanged -= OnActiveProfileChanged;
        _nativeAudio.LifecycleNotice -= OnNativeAudioNotice;
        await EndCallAsync().ConfigureAwait(false);
        await _nativeAudio.DisposeAsync().ConfigureAwait(false);
        _callGate.Dispose();
    }

    private async Task ReadVoiceEventsAsync(IRealtimeVoiceSession session, long epoch, string profileId, CancellationToken ct)
    {
        try
        {
            await foreach (var evt in session.ReadEventsAsync(ct).ConfigureAwait(false))
            {
                if (!_profileManager.IsCurrentEpoch(epoch, profileId))
                {
                    break;
                }

                if (!evt.AudioPayload.IsEmpty)
                {
                    if (_activeCall is not null && !_activeCall.IsCounterpartySpeaking)
                    {
                        _activeCall = _activeCall with { IsCounterpartySpeaking = true };
                        NotifyChanged();
                    }

                    await _nativeAudio.EnqueuePlaybackPcmAsync(evt.AudioPayload, ct).ConfigureAwait(false);
                    continue;
                }

                switch (evt.Type)
                {
                    case "transcript.partial" or "transcript.final":
                        if (!string.IsNullOrWhiteSpace(evt.Text))
                        {
                            _liveTranscript = evt.Text;
                            NotifyChanged();
                        }
                        break;

                    case "response.completed" or "audio.output.finished":
                        if (_activeCall is not null)
                        {
                            _activeCall = _activeCall with { IsCounterpartySpeaking = false };
                            NotifyChanged();
                        }
                        break;

                    case "error":
                        _statusMessage = $"Voice gateway error ({evt.ErrorCode ?? "unknown"}): {evt.Reason ?? evt.Text ?? "unexpected error"}";
                        NotifyChanged();
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal teardown or profile switch.
        }
        catch (Exception ex)
        {
            if (_profileManager.IsCurrentEpoch(epoch, profileId))
            {
                _statusMessage = $"Voice transport closed: {ex.Message}";
                NotifyChanged();
            }
        }
    }

    private void OnActiveProfileChanged(MessagingProfileRecord? profile, long epoch)
    {
        if (_activeCall is not null
            && (_boundEpoch != epoch || !string.Equals(_boundProfileId, profile?.Identity.ProfileId, StringComparison.Ordinal)))
        {
            _ = EndCallAsync();
        }
    }

    private void OnNativeAudioNotice(string notice)
    {
        _statusMessage = notice;
        NotifyChanged();
    }

    private async Task EndCallUnsafeAsync(string reason)
    {
        if (_callCts is not null)
        {
            try { _callCts.Cancel(); } catch { }
        }

        await _nativeAudio.StopAllAsync(reason).ConfigureAwait(false);

        if (_voiceSession is not null)
        {
            try { await _voiceSession.DisposeAsync().ConfigureAwait(false); } catch { }
            _voiceSession = null;
        }

        if (_eventReaderTask is not null)
        {
            try { await _eventReaderTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
            _eventReaderTask = null;
        }

        _voiceHttpClient?.Dispose();
        _voiceHttpClient = null;

        _callCts?.Dispose();
        _callCts = null;

        _activeCall = null;
        _profileManager.SetActiveCallState(false, null);
        _statusMessage = $"Call ended ({reason}). Microphone released.";
        NotifyChanged();
    }

    private void NotifyChanged() => StateChanged?.Invoke();
}
