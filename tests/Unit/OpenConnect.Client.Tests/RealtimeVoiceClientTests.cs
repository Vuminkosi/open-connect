using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Abstractions.Speech;
using OpenConnect.Client;
using Xunit;

namespace OpenConnect.Client.Tests;

public sealed class RealtimeVoiceClientTests
{
    [Fact]
    public void VoiceClientOptions_DuplexFlagsDefaultToFalseWhilePreservingExistingDefaults()
    {
        var options = new VoiceClientOptions();

        Assert.True(options.EnableLiveTranscription);
        Assert.True(options.EnableVoiceRecording);
        Assert.True(options.EnablePlayback);
        Assert.True(options.EnableBargeIn);
        Assert.False(options.EnableContinuousConversation);
        Assert.False(options.EnableStreamingPlayback);
        Assert.False(options.EnableSemanticTurnDetection);
    }

    [Fact]
    public void AddOpenConnectClient_RegistersIRealtimeVoiceClient()
    {
        var services = new ServiceCollection();
        services.AddOpenConnectClient(new Uri("https://gateway.example.test/openconnect/v1"));

        using var provider = services.BuildServiceProvider();
        var voiceClient = provider.GetRequiredService<IRealtimeVoiceClient>();

        Assert.NotNull(voiceClient);
        Assert.IsType<OpenConnectClient>(voiceClient);
    }

    [Fact]
    public void AddOpenConnectClient_OptionsOverload_RegistersIRealtimeVoiceClient()
    {
        var services = new ServiceCollection();
        services.AddOpenConnectClient(options =>
        {
            options.ApiBaseAddress = new Uri("https://gateway.example.test/openconnect/v1");
            options.WebSocketAddress = new Uri("wss://gateway.example.test/openconnect/v1");
        });

        using var provider = services.BuildServiceProvider();
        var voiceClient = provider.GetRequiredService<IRealtimeVoiceClient>();

        Assert.NotNull(voiceClient);
        Assert.IsType<OpenConnectClient>(voiceClient);
    }

    [Fact]
    public async Task RealtimeVoiceSession_EndUtteranceActsAsBarrierAfterQueuedPcmWhileInterruptRemainsUrgent()
    {
        var releaseFirstSend = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstSendEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sentFrames = new ConcurrentQueue<(WebSocketMessageType Type, string? Text, int Length)>();

        using var socket = new ControlledWebSocket(async (buffer, messageType, ct) =>
        {
            var text = messageType == WebSocketMessageType.Text ? Encoding.UTF8.GetString(buffer.Span) : null;
            sentFrames.Enqueue((messageType, text, buffer.Length));
            if (sentFrames.Count == 1)
            {
                firstSendEntered.TrySetResult();
                await releaseFirstSend.Task.WaitAsync(ct);
            }
        });

        await using var session = new RealtimeVoiceSession(socket, "sess-1", "vc-1", maxBufferedAudioFrames: 16);

        // Send PCM #1 (enters writer and blocks on releaseFirstSend), then queue PCM #2, PCM #3, speech.ended, and urgent interrupt.
        await session.SendAudioAsync(new byte[64]);
        await firstSendEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await session.SendAudioAsync(new byte[64]);
        await session.SendAudioAsync(new byte[64]);
        await session.EndUtteranceAsync();
        await session.InterruptAsync(new VoiceInterruptRequest("int-urgent", "resp-1", 1, 0, "barge_in"));

        // Unblock writer and wait for all 5 frames to be sent.
        releaseFirstSend.TrySetResult();
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (sentFrames.Count < 5 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        var ordered = sentFrames.ToArray();
        Assert.Equal(5, ordered.Length);
        // Frame 0 is PCM #1 (already in flight).
        Assert.Equal(WebSocketMessageType.Binary, ordered[0].Type);
        // Frame 1 MUST be the urgent response.interrupt preempting queued PCM #2/#3.
        Assert.Equal(WebSocketMessageType.Text, ordered[1].Type);
        Assert.Contains("\"type\":\"response.interrupt\"", ordered[1].Text, StringComparison.Ordinal);
        // Frames 2 & 3 are PCM #2 and PCM #3.
        Assert.Equal(WebSocketMessageType.Binary, ordered[2].Type);
        Assert.Equal(WebSocketMessageType.Binary, ordered[3].Type);
        // Frame 4 MUST be speech.ended AFTER all previously accepted PCM frames (VI-04).
        Assert.Equal(WebSocketMessageType.Text, ordered[4].Type);
        Assert.Contains("\"type\":\"speech.ended\"", ordered[4].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RealtimeVoiceSession_WriterFaultFailsQueuedCallersAndEndsReadLoop()
    {
        var faultTriggered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var socket = new ControlledWebSocket((_, _, _) =>
        {
            faultTriggered.TrySetResult();
            throw new WebSocketException("simulated_send_failure");
        });

        await using var session = new RealtimeVoiceSession(socket, "sess-fault", "vc-fault", maxBufferedAudioFrames: 16);

        var readTask = Task.Run(async () =>
        {
            await foreach (var _ in session.ReadEventsAsync())
            {
            }
        });

        await socket.ReceiveStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        // Trigger the writer fault.
        await session.SendAudioAsync(new byte[32]);
        await faultTriggered.Task.WaitAsync(TimeSpan.FromSeconds(2));

        // Subsequent sends must fail instead of silently enqueuing or hanging (VI-06).
        await Assert.ThrowsAsync<WebSocketException>(async () =>
        {
            for (var i = 0; i < 32; i++)
            {
                await session.SendAudioAsync(new byte[32]);
                await Task.Delay(5);
            }
        });

        await Assert.ThrowsAsync<WebSocketException>(async () => await session.EndUtteranceAsync());

        // The reader reports the transport fault whether it started before or after the writer failed.
        await Assert.ThrowsAsync<WebSocketException>(async () =>
            await readTask.WaitAsync(TimeSpan.FromSeconds(2)));

        await Assert.ThrowsAsync<WebSocketException>(async () =>
        {
            await foreach (var _ in session.ReadEventsAsync())
            {
            }
        });
    }

    private sealed class ControlledWebSocket(Func<ReadOnlyMemory<byte>, WebSocketMessageType, CancellationToken, Task> onSend) : WebSocket
    {
        private WebSocketState _state = WebSocketState.Open;

        public TaskCompletionSource ReceiveStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => RealtimeVoiceSession.SubProtocol;

        public override void Abort() => _state = WebSocketState.Aborted;

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.Closed;
            return Task.CompletedTask;
        }

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _state = WebSocketState.CloseSent;
            return Task.CompletedTask;
        }

        public override void Dispose() => _state = WebSocketState.Closed;

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            ReceiveStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
        }

        public override async ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            ReceiveStarted.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new ValueWebSocketReceiveResult(0, WebSocketMessageType.Close, true);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            onSend(buffer.AsMemory(), messageType, cancellationToken);

        public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, WebSocketMessageFlags messageFlags, CancellationToken cancellationToken) =>
            new(onSend(buffer, messageType, cancellationToken));
    }
}
