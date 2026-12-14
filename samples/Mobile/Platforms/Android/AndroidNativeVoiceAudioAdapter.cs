#if ANDROID
using System.Threading.Channels;
using Android.Content;
using Android.Media;
using OpenConnect.Samples.Mobile.Services.NativeCalling;

namespace OpenConnect.Samples.Mobile.Platforms.Android;

/// <summary>
/// Native Android <see cref="AudioRecord"/> + <see cref="AudioTrack"/> adapter for 24 kHz mono PCM16LE
/// full-duplex voice calls. Uses bounded channels, honors audio focus loss, flushes playback on barge-in,
/// and releases native audio hardware deterministically on stop/background/revocation.
/// </summary>
public sealed class AndroidNativeVoiceAudioAdapter : Java.Lang.Object, INativeVoiceAudioAdapter, AudioManager.IOnAudioFocusChangeListener
{
    public const int TargetSampleRateHz = 24_000;
    // 20 ms frame at 24 kHz mono PCM16LE = 480 samples * 2 bytes = 960 bytes.
    private const int FrameBytes = 960;
    private const int MaxBufferedFrames = 64;

    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);

    private AudioRecord? _audioRecord;
    private AudioTrack? _audioTrack;
    private AudioManager? _audioManager;
    private AudioFocusRequestClass? _focusRequest;

    private CancellationTokenSource? _captureCts;
    private Task? _captureReadTask;
    private Task? _captureForwardTask;
    private Channel<byte[]>? _captureChannel;

    private CancellationTokenSource? _playbackCts;
    private Task? _playbackTask;
    private Channel<byte[]>? _playbackChannel;

    private volatile bool _isCapturing;
    private volatile bool _isPlaying;
    private volatile bool _isMuted;
    private long _capturedFrames;
    private long _droppedCaptureFrames;
    private long _playedSamples;

    public int SampleRateHz => TargetSampleRateHz;
    public bool IsPlatformSupported => true;
    public bool IsCapturing => _isCapturing;
    public bool IsPlaying => _isPlaying;
    public bool IsMuted
    {
        get => _isMuted;
        set => _isMuted = value;
    }

    public long CapturedFrameCount => Interlocked.Read(ref _capturedFrames);
    public long DroppedCaptureFrameCount => Interlocked.Read(ref _droppedCaptureFrames);
    public long PlayedSampleCount => Interlocked.Read(ref _playedSamples);

    public event Action<string>? LifecycleNotice;

    public async Task StartCaptureAsync(
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onPcmFrame,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onPcmFrame);
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await StopCaptureUnsafeAsync().ConfigureAwait(false);
            RequestAudioFocusUnsafe();

            var minBufferSize = AudioRecord.GetMinBufferSize(
                TargetSampleRateHz,
                ChannelIn.Mono,
                Encoding.Pcm16bit);

            if (minBufferSize <= 0)
            {
                throw new InvalidOperationException("Android AudioRecord does not support 24 kHz mono PCM16LE on this device.");
            }

            var bufferSize = Math.Max(minBufferSize * 2, FrameBytes * 8);
            var record = new AudioRecord(
                AudioSource.VoiceCommunication,
                TargetSampleRateHz,
                ChannelIn.Mono,
                Encoding.Pcm16bit,
                bufferSize);

            if (record.State != State.Initialized)
            {
                record.Release();
                record.Dispose();
                throw new InvalidOperationException("Failed to initialize Android AudioRecord.");
            }

            _audioRecord = record;
            _captureCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var ct = _captureCts.Token;

            _captureChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(MaxBufferedFrames)
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.DropOldest
            }, dropped => Interlocked.Increment(ref _droppedCaptureFrames));

            Interlocked.Exchange(ref _capturedFrames, 0);
            Interlocked.Exchange(ref _droppedCaptureFrames, 0);

            record.StartRecording();
            _isCapturing = true;

            _captureReadTask = Task.Run(() => RunCaptureReadLoop(record, _captureChannel.Writer, ct), CancellationToken.None);
            _captureForwardTask = Task.Run(() => RunCaptureForwardLoopAsync(_captureChannel.Reader, onPcmFrame, ct), CancellationToken.None);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async ValueTask EnqueuePlaybackPcmAsync(ReadOnlyMemory<byte> pcm16Le, CancellationToken cancellationToken = default)
    {
        if (pcm16Le.IsEmpty)
        {
            return;
        }

        if (_playbackChannel is null)
        {
            await EnsurePlaybackStartedAsync(cancellationToken).ConfigureAwait(false);
        }

        var channel = _playbackChannel;
        if (channel is not null)
        {
            await channel.Writer.WriteAsync(pcm16Le.ToArray(), cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask InterruptPlaybackAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_playbackChannel is not null)
            {
                while (_playbackChannel.Reader.TryRead(out _))
                {
                    // Drain stale queued TTS audio immediately for low-latency barge-in.
                }
            }

            if (_audioTrack is { State: AudioTrackState.Initialized } track)
            {
                try
                {
                    track.Pause();
                    track.Flush();
                    track.Play();
                }
                catch
                {
                    // Ignore transient state errors during teardown.
                }
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAllAsync(string reason = "stopped")
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCaptureUnsafeAsync().ConfigureAwait(false);
            await StopPlaybackUnsafeAsync().ConfigureAwait(false);
            AbandonAudioFocusUnsafe();
            LifecycleNotice?.Invoke($"Native audio stopped ({reason}).");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public void OnAudioFocusChange(AudioFocus focusChange)
    {
        if (focusChange is AudioFocus.Loss or AudioFocus.LossTransient or AudioFocus.LossTransientCanDuck)
        {
            _ = StopAllAsync($"audio focus lost: {focusChange}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAllAsync("disposed").ConfigureAwait(false);
        _lifecycleLock.Dispose();
    }

    private async Task EnsurePlaybackStartedAsync(CancellationToken cancellationToken)
    {
        await _lifecycleLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_audioTrack is not null && _playbackChannel is not null)
            {
                return;
            }

            var minBufferSize = AudioTrack.GetMinBufferSize(
                TargetSampleRateHz,
                ChannelOut.Mono,
                Encoding.Pcm16bit);

            var bufferSize = Math.Max(minBufferSize * 2, FrameBytes * 8);
            var attributes = new AudioAttributes.Builder()
                .SetUsage(AudioUsageKind.VoiceCommunication)!
                .SetContentType(AudioContentType.Speech)!
                .Build();

            var format = new AudioFormat.Builder()
                .SetEncoding(Encoding.Pcm16bit)!
                .SetSampleRate(TargetSampleRateHz)!
                .SetChannelMask(ChannelOut.Mono)!
                .Build();

            var track = new AudioTrack.Builder()
                .SetAudioAttributes(attributes!)!
                .SetAudioFormat(format!)!
                .SetBufferSizeInBytes(bufferSize)!
                .SetTransferMode(AudioTrackMode.Stream)!
                .Build();

            if (track.State != AudioTrackState.Initialized)
            {
                track.Release();
                track.Dispose();
                throw new InvalidOperationException("Failed to initialize Android AudioTrack.");
            }

            _audioTrack = track;
            _playbackCts = new CancellationTokenSource();
            _playbackChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(MaxBufferedFrames)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            });

            Interlocked.Exchange(ref _playedSamples, 0);
            track.Play();
            _isPlaying = true;
            _playbackTask = Task.Run(() => RunPlaybackLoopAsync(track, _playbackChannel.Reader, _playbackCts.Token), CancellationToken.None);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private void RunCaptureReadLoop(AudioRecord record, ChannelWriter<byte[]> writer, CancellationToken ct)
    {
        var readBuffer = new byte[FrameBytes];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var read = record.Read(readBuffer, 0, readBuffer.Length);
                if (read <= 0)
                {
                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    continue;
                }

                // Ensure even byte length for PCM16LE.
                var validBytes = read & ~1;
                if (validBytes <= 0 || _isMuted)
                {
                    continue;
                }

                var frame = new byte[validBytes];
                Buffer.BlockCopy(readBuffer, 0, frame, 0, validBytes);
                writer.TryWrite(frame);
                Interlocked.Increment(ref _capturedFrames);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on stop.
        }
        catch (Exception ex)
        {
            LifecycleNotice?.Invoke($"Microphone capture ended: {ex.Message}");
        }
        finally
        {
            writer.TryComplete();
        }
    }

    private async Task RunCaptureForwardLoopAsync(
        ChannelReader<byte[]> reader,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onPcmFrame,
        CancellationToken ct)
    {
        try
        {
            await foreach (var frame in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await onPcmFrame(frame, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on stop.
        }
        catch (Exception ex)
        {
            LifecycleNotice?.Invoke($"Audio send loop stopped: {ex.Message}");
        }
    }

    private async Task RunPlaybackLoopAsync(AudioTrack track, ChannelReader<byte[]> reader, CancellationToken ct)
    {
        try
        {
            await foreach (var chunk in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (chunk.Length == 0)
                {
                    continue;
                }

                var written = track.Write(chunk, 0, chunk.Length);
                if (written > 0)
                {
                    Interlocked.Add(ref _playedSamples, written / 2);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on stop.
        }
        catch (Exception ex)
        {
            LifecycleNotice?.Invoke($"Audio playback stopped: {ex.Message}");
        }
    }

    private async Task StopCaptureUnsafeAsync()
    {
        _isCapturing = false;

        if (_captureCts is not null)
        {
            try { _captureCts.Cancel(); } catch { }
        }

        if (_audioRecord is not null)
        {
            try
            {
                if (_audioRecord.RecordingState == RecordState.Recording)
                {
                    _audioRecord.Stop();
                }
            }
            catch { }
        }

        _captureChannel?.Writer.TryComplete();

        if (_captureReadTask is not null)
        {
            try { await _captureReadTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
            _captureReadTask = null;
        }

        if (_captureForwardTask is not null)
        {
            try { await _captureForwardTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
            _captureForwardTask = null;
        }

        if (_audioRecord is not null)
        {
            try { _audioRecord.Release(); } catch { }
            _audioRecord.Dispose();
            _audioRecord = null;
        }

        _captureCts?.Dispose();
        _captureCts = null;
        _captureChannel = null;
    }

    private async Task StopPlaybackUnsafeAsync()
    {
        _isPlaying = false;

        if (_playbackCts is not null)
        {
            try { _playbackCts.Cancel(); } catch { }
        }

        _playbackChannel?.Writer.TryComplete();

        if (_playbackTask is not null)
        {
            try { await _playbackTask.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false); } catch { }
            _playbackTask = null;
        }

        if (_audioTrack is not null)
        {
            try
            {
                _audioTrack.Pause();
                _audioTrack.Flush();
                _audioTrack.Stop();
            }
            catch { }

            try { _audioTrack.Release(); } catch { }
            _audioTrack.Dispose();
            _audioTrack = null;
        }

        _playbackCts?.Dispose();
        _playbackCts = null;
        _playbackChannel = null;
    }

    private void RequestAudioFocusUnsafe()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            return;
        }

        _audioManager ??= global::Android.App.Application.Context.GetSystemService(Context.AudioService) as AudioManager;
        if (_audioManager is null)
        {
            return;
        }

        var attrs = new AudioAttributes.Builder()
            .SetUsage(AudioUsageKind.VoiceCommunication)!
            .SetContentType(AudioContentType.Speech)!
            .Build();

        _focusRequest = new AudioFocusRequestClass.Builder(AudioFocus.GainTransient)
            .SetAudioAttributes(attrs!)!
            .SetOnAudioFocusChangeListener(this)!
            .Build();

        if (_focusRequest is not null)
        {
            _audioManager.RequestAudioFocus(_focusRequest);
        }
    }

    private void AbandonAudioFocusUnsafe()
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(26) && _audioManager is not null && _focusRequest is not null)
        {
            try
            {
                _audioManager.AbandonAudioFocusRequest(_focusRequest);
            }
            catch
            {
                // Ignore focus abandonment errors during teardown.
            }

            _focusRequest.Dispose();
            _focusRequest = null;
        }
    }
}
#endif
