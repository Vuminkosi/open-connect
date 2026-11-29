using System.Threading.Channels;

namespace OpenConnect.Samples.Mobile.Services.NativeCalling;

/// <summary>
/// Platform-native full-duplex 24 kHz mono PCM16LE audio adapter for <c>openconnect.voice.v2</c>.
/// Enforces bounded queues, explicit start/stop lifecycle, barge-in playback flush, and clean hardware release.
/// </summary>
public interface INativeVoiceAudioAdapter : IAsyncDisposable
{
    int SampleRateHz { get; }
    bool IsPlatformSupported { get; }
    bool IsCapturing { get; }
    bool IsPlaying { get; }
    bool IsMuted { get; set; }
    long CapturedFrameCount { get; }
    long DroppedCaptureFrameCount { get; }
    long PlayedSampleCount { get; }

    event Action<string>? LifecycleNotice;

    Task StartCaptureAsync(
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onPcmFrame,
        CancellationToken cancellationToken = default);

    ValueTask EnqueuePlaybackPcmAsync(
        ReadOnlyMemory<byte> pcm16Le,
        CancellationToken cancellationToken = default);

    ValueTask InterruptPlaybackAsync(CancellationToken cancellationToken = default);

    Task StopAllAsync(string reason = "stopped");
}

/// <summary>
/// Non-Android fallback adapter that reports unsupported native capture honestly without throwing
/// or synthesizing fake microphone audio.
/// </summary>
public sealed class FallbackNativeVoiceAudioAdapter : INativeVoiceAudioAdapter
{
    public int SampleRateHz => 24_000;
    public bool IsPlatformSupported => false;
    public bool IsCapturing => false;
    public bool IsPlaying => false;
    public bool IsMuted { get; set; }
    public long CapturedFrameCount => 0;
    public long DroppedCaptureFrameCount => 0;
    public long PlayedSampleCount => 0;

    public event Action<string>? LifecycleNotice;

    public Task StartCaptureAsync(
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onPcmFrame,
        CancellationToken cancellationToken = default)
    {
        LifecycleNotice?.Invoke("Native AudioRecord/AudioTrack capture is only active on Android devices.");
        return Task.CompletedTask;
    }

    public ValueTask EnqueuePlaybackPcmAsync(ReadOnlyMemory<byte> pcm16Le, CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;

    public ValueTask InterruptPlaybackAsync(CancellationToken cancellationToken = default) =>
        ValueTask.CompletedTask;

    public Task StopAllAsync(string reason = "stopped") => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
