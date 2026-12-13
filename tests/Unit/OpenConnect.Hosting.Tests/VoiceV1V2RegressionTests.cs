using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Persistence;
using OpenConnect.Abstractions.Speech;
using OpenConnect.Core;
using OpenConnect.Core.Configuration;
using OpenConnect.Hosting.AspNetCore;
using OpenConnect.Hosting.AspNetCore.Execution;
using OpenConnect.Hosting.AspNetCore.Voice;
using Xunit;

namespace OpenConnect.Hosting.Tests;

public sealed class VoiceV1V2RegressionTests
{
    [Theory]
    [InlineData("v1", FirewallMode.LocalOnly, true, false, true, true)]
    [InlineData("v1", FirewallMode.LocalOnly, false, true, true, true)]
    [InlineData("v1", FirewallMode.StrictLocal, false, false, true, true)]
    [InlineData("v1", FirewallMode.PolicyControlled, true, true, false, true)]
    [InlineData("v1", FirewallMode.PolicyControlled, true, true, true, false)]
    [InlineData("v2", FirewallMode.LocalOnly, true, false, true, true)]
    [InlineData("v2", FirewallMode.LocalOnly, false, true, true, true)]
    [InlineData("v2", FirewallMode.StrictLocal, false, false, true, true)]
    [InlineData("v2", FirewallMode.PolicyControlled, true, true, false, true)]
    [InlineData("v2", FirewallMode.PolicyControlled, true, true, true, false)]
    public async Task SharedAudioEgressPolicy_DeniesExternalSdkSttWithZeroBytesAcrossV1AndV2(
        string protocol,
        FirewallMode mode,
        bool approvedAudioEgress,
        bool requireApproved,
        bool providerVerified,
        bool liveTranscriptionEnabled)
    {
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var sessions = new InMemorySessionStore();
        var session = sessions.Create(tenant, principal);

        var spyStt = new SpySttClient();
        var voiceOptions = new OpenConnectVoiceOptions
        {
            EnableContinuousConversation = protocol == "v2",
            EnableLiveTranscription = liveTranscriptionEnabled
        };
        var coreOptions = new OpenConnectOptions();
        coreOptions.Privacy.Enabled = true;
        coreOptions.Privacy.Mode = mode;

        var cloudOptions = new CloudTranscriptionOptions
        {
            Provider = "cloud-muse",
            Mode = CloudTranscriptionMode.Endpointing,
            RequireApprovedAudioEgress = requireApproved,
            ApprovedAudioEgressPolicy = approvedAudioEgress,
            ProviderCapabilitiesVerified = providerVerified
        };

        var services = new ServiceCollection()
            .AddSingleton(sessions)
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<IOptions<OpenConnectVoiceOptions>>(Options.Create(voiceOptions))
            .AddSingleton<IOptions<OpenConnectOptions>>(Options.Create(coreOptions))
            .AddSingleton<IOptions<CloudTranscriptionOptions>>(Options.Create(cloudOptions))
            .AddSingleton(new DuplexVoiceSessionCoordinator(Options.Create(voiceOptions)))
            .AddSingleton<IRealtimeSpeechToTextClient>(spyStt)
            .BuildServiceProvider();

        var socket = protocol == "v1"
            ? new QueuedTestSocket(
            [
                (WebSocketMessageType.Text, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    sessionId = session.Id.Value.ToString(),
                    captureId = Guid.NewGuid().ToString(),
                    speechEpoch = 1,
                    sampleRate = 24000,
                    channels = 1,
                    bitsPerSample = 16
                }))),
                (WebSocketMessageType.Binary, new byte[64])
            ])
            : new QueuedTestSocket(
            [
                (WebSocketMessageType.Text, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                {
                    version = 2,
                    type = "session.open",
                    sessionId = session.Id.Value.ToString(),
                    voiceConnectionId = Ulid.NewUlid().ToString()
                }))),
                (WebSocketMessageType.Text, Encoding.UTF8.GetBytes("""{"version":2,"type":"speech.started","captureId":"cap-policy"}""")),
                (WebSocketMessageType.Binary, EncodeMicFrame(1, 0, 0, 64)),
                (WebSocketMessageType.Text, Encoding.UTF8.GetBytes("""{"version":2,"type":"speech.ended"}""")),
                (WebSocketMessageType.Text, Encoding.UTF8.GetBytes("""{"version":2,"type":"session.close"}"""))
            ]);

        var subProtocol = protocol == "v1" ? "openconnect.voice.v1" : VoiceDuplexSessionHandler.SubProtocol;
        var wsFeature = new TestWebSocketFeature([subProtocol], socket);
        var context = CreateAuthenticatedContext(services, tenant, principal, wsFeature);

        await VoiceRealtimeWebSocketHandler.HandleAsync(context, session.Id.Value.ToString(), CancellationToken.None);

        // Zero external STT connections and zero external PCM bytes transmitted.
        Assert.Equal(0, spyStt.CallCount);
        Assert.Equal(0, spyStt.ReceivedBytes);
    }

    [Fact]
    public async Task LegacyVoiceAudioUploadEndpoint_Returns503CapabilityUnavailableInsteadOfAccepted()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddAuthorization();
        var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            ctx.User = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim("tenant_id", Ulid.NewUlid().ToString()),
                new Claim(ClaimTypes.NameIdentifier, Ulid.NewUlid().ToString())
            ], "test"));
            await next();
        });
        app.UseAuthorization();
        app.MapOpenConnectVoice();
        await app.StartAsync();

        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };
            using var content = new ByteArrayContent(new byte[128]);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/wav");

            using var response = await client.PostAsync("/openconnect/v1/voice/audio", content);
            var body = await response.Content.ReadAsStringAsync();

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Contains(ErrorCodes.CapabilityUnavailable, body, StringComparison.Ordinal);
            Assert.DoesNotContain("\"accepted\"", body, StringComparison.Ordinal);
        }
        finally
        {
            await app.StopAsync();
        }
    }

    [Fact]
    public async Task HangingSttFinalization_DoesNotBlockControlInterruptAndEnforcesBoundedDeadline()
    {
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var sessions = new InMemorySessionStore();
        var session = sessions.Create(tenant, principal);

        var options = new OpenConnectVoiceOptions { EnableContinuousConversation = true };
        var coordinator = new DuplexVoiceSessionCoordinator(Options.Create(options));
        var hangingStt = new HangingSttClient();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Voice:SttFinalizationTimeoutMs"] = "250"
            })
            .Build();

        var services = new ServiceCollection()
            .AddSingleton(sessions)
            .AddSingleton<IConfiguration>(config)
            .AddSingleton<IOptions<OpenConnectVoiceOptions>>(Options.Create(options))
            .AddSingleton(coordinator)
            .AddSingleton<IRealtimeSpeechToTextClient>(hangingStt)
            .BuildServiceProvider();

        var socket = new InteractiveTestSocket();
        var context = CreateAuthenticatedContext(services, tenant, principal, new TestWebSocketFeature([VoiceDuplexSessionHandler.SubProtocol], socket));
        var runTask = VoiceDuplexSessionHandler.HandleSocketAsync(socket, context, session.Id.Value.ToString(), tenant.Value, principal.Value, CancellationToken.None);

        socket.EnqueueText(JsonSerializer.Serialize(new { version = 2, type = "session.open", sessionId = session.Id.Value.ToString() }));
        socket.EnqueueText("""{"version":2,"type":"speech.started","captureId":"cap-hang"}""");
        socket.EnqueueBinary(EncodeMicFrame(1, 0, 0, 960));
        socket.EnqueueText("""{"version":2,"type":"speech.ended"}""");

        // Immediately send an interrupt while STT is hung — control reader must process it promptly (VI-05).
        socket.EnqueueText(JsonSerializer.Serialize(new
        {
            version = 2,
            type = "response.interrupt",
            requestId = "int-while-stt-hung",
            speechEpoch = 1,
            playedSamples = 0,
            reason = "user_barge_in"
        }));

        var cancelled = await socket.WaitForSentTextAsync(
            t => t.Contains("\"type\":\"response.cancelled\"", StringComparison.Ordinal),
            TimeSpan.FromSeconds(1));
        Assert.NotNull(cancelled);

        socket.EnqueueText("""{"version":2,"type":"session.close"}""");
        await runTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(hangingStt.WasCancelled);
    }

    [Fact]
    public async Task SequenceOrSampleContinuityGap_EmitsErrorAndRefusesToAdmitIncompleteUtterance()
    {
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var sessions = new InMemorySessionStore();
        var session = sessions.Create(tenant, principal);

        var options = new OpenConnectVoiceOptions { EnableContinuousConversation = true };
        var coordinator = new DuplexVoiceSessionCoordinator(Options.Create(options));
        var stt = new ImmediateFinalSttClient("delete all files");
        var dispatcher = new RecordingDispatcher();

        var services = new ServiceCollection()
            .AddSingleton(sessions)
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<IOptions<OpenConnectVoiceOptions>>(Options.Create(options))
            .AddSingleton(coordinator)
            .AddSingleton<IRealtimeSpeechToTextClient>(stt)
            .AddSingleton<IHostTaskExecutionDispatcher>(dispatcher)
            .AddSingleton<IHostTaskExecutor, NoOpExecutor>()
            .AddSingleton<IHostTaskExecutionAuthorizer, AllowAllAuthorizer>()
            .BuildServiceProvider();

        // Frame 0 has sequence=0, offset=0 (480 samples). Frame 1 jumps to sequence=2, offset=960 (missing frame 1!).
        var socket = new QueuedTestSocket(
        [
            (WebSocketMessageType.Text, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { version = 2, type = "session.open", sessionId = session.Id.Value.ToString() }))),
            (WebSocketMessageType.Text, Encoding.UTF8.GetBytes("""{"version":2,"type":"speech.started","captureId":"cap-gap"}""")),
            (WebSocketMessageType.Binary, EncodeMicFrame(1, sequence: 0, sampleOffset: 0, pcmBytes: 960)),
            (WebSocketMessageType.Binary, EncodeMicFrame(1, sequence: 2, sampleOffset: 960, pcmBytes: 960)),
            (WebSocketMessageType.Text, Encoding.UTF8.GetBytes("""{"version":2,"type":"speech.ended"}""")),
            (WebSocketMessageType.Text, Encoding.UTF8.GetBytes("""{"version":2,"type":"session.close"}"""))
        ]);

        var context = CreateAuthenticatedContext(services, tenant, principal, new TestWebSocketFeature([VoiceDuplexSessionHandler.SubProtocol], socket));
        await VoiceDuplexSessionHandler.HandleSocketAsync(socket, context, session.Id.Value.ToString(), tenant.Value, principal.Value, CancellationToken.None);

        Assert.Contains(socket.SentText, t => t.Contains("audio_continuity_gap", StringComparison.Ordinal));
        Assert.Contains(socket.SentText, t => t.Contains("incomplete_utterance_audio_gap", StringComparison.Ordinal));
        // Known-incomplete utterance must NEVER be admitted as a complete durable turn (VI-07).
        Assert.Empty(dispatcher.Admissions);
    }

    [Fact]
    public async Task HostWriterFault_TerminatesSessionCleanlyWithoutDeadlock()
    {
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var sessions = new InMemorySessionStore();
        var session = sessions.Create(tenant, principal);

        var options = new OpenConnectVoiceOptions { EnableContinuousConversation = true };
        var coordinator = new DuplexVoiceSessionCoordinator(Options.Create(options));
        var services = new ServiceCollection()
            .AddSingleton(sessions)
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<IOptions<OpenConnectVoiceOptions>>(Options.Create(options))
            .AddSingleton(coordinator)
            .BuildServiceProvider();

        var socket = new FaultOnSendSocket(
        [
            (WebSocketMessageType.Text, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { version = 2, type = "session.open", sessionId = session.Id.Value.ToString() })))
        ]);

        var context = CreateAuthenticatedContext(services, tenant, principal, new TestWebSocketFeature([VoiceDuplexSessionHandler.SubProtocol], socket));
        await VoiceDuplexSessionHandler.HandleSocketAsync(socket, context, session.Id.Value.ToString(), tenant.Value, principal.Value, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(2));
    }

    private static byte[] EncodeMicFrame(long speechEpoch, long sequence, long sampleOffset, int pcmBytes)
    {
        var header = new VoiceAudioFrameHeader(VoiceAudioStreamKind.MicInput, 1, speechEpoch, sequence, sampleOffset);
        var frame = new byte[VoiceBinaryFrameCodec.HeaderSize + pcmBytes];
        Assert.True(VoiceBinaryFrameCodec.TryEncode(header, new byte[pcmBytes], frame, out _));
        return frame;
    }

    private static DefaultHttpContext CreateAuthenticatedContext(
        IServiceProvider services,
        TenantId tenant,
        PrincipalId principal,
        IHttpWebSocketFeature wsFeature)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("tenant_id", tenant.Value.ToString()),
            new Claim(ClaimTypes.NameIdentifier, principal.Value.ToString())
        ], "test"));
        if (wsFeature is TestWebSocketFeature testFeature)
            context.Request.Headers.SecWebSocketProtocol = string.Join(", ", testFeature.RequestedProtocols);
        context.Features.Set(wsFeature);
        return context;
    }

    private sealed class SpySttClient : IRealtimeSpeechToTextClient
    {
        public int CallCount { get; private set; }
        public long ReceivedBytes { get; private set; }
        public bool IsConfigured => true;

        public async Task<RealtimeTranscriptionResult> TranscribePcmAsync(
            Stream pcm24kMono16Bit,
            CancellationToken cancellationToken = default,
            Func<RealtimePartialTranscript, CancellationToken, ValueTask>? onPartialTranscript = null,
            Func<RealtimeTranscriptTurn, CancellationToken, ValueTask>? onFinalTranscript = null)
        {
            CallCount++;
            var buffer = new byte[1024];
            int read;
            while ((read = await pcm24kMono16Bit.ReadAsync(buffer, cancellationToken)) > 0)
            {
                ReceivedBytes += read;
            }
            return new RealtimeTranscriptionResult("spy-session", [new RealtimeTranscriptTurn(0, "spy")]);
        }
    }

    private sealed class HangingSttClient : IRealtimeSpeechToTextClient
    {
        public bool IsConfigured => true;
        public bool WasCancelled { get; private set; }

        public async Task<RealtimeTranscriptionResult> TranscribePcmAsync(
            Stream pcm24kMono16Bit,
            CancellationToken cancellationToken = default,
            Func<RealtimePartialTranscript, CancellationToken, ValueTask>? onPartialTranscript = null,
            Func<RealtimeTranscriptTurn, CancellationToken, ValueTask>? onFinalTranscript = null)
        {
            try
            {
                var buffer = new byte[1024];
                while (await pcm24kMono16Bit.ReadAsync(buffer, cancellationToken) > 0)
                { }
                // Simulate a provider that never finalizes after PCM EOF.
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return new RealtimeTranscriptionResult("hang-session", []);
            }
            catch (OperationCanceledException)
            {
                WasCancelled = true;
                throw;
            }
        }
    }

    private sealed class ImmediateFinalSttClient(string transcript) : IRealtimeSpeechToTextClient
    {
        public bool IsConfigured => true;

        public async Task<RealtimeTranscriptionResult> TranscribePcmAsync(
            Stream pcm24kMono16Bit,
            CancellationToken cancellationToken = default,
            Func<RealtimePartialTranscript, CancellationToken, ValueTask>? onPartialTranscript = null,
            Func<RealtimeTranscriptTurn, CancellationToken, ValueTask>? onFinalTranscript = null)
        {
            var buffer = new byte[1024];
            while (await pcm24kMono16Bit.ReadAsync(buffer, cancellationToken) > 0)
            { }
            var turn = new RealtimeTranscriptTurn(0, transcript);
            if (onFinalTranscript is not null)
            {
                await onFinalTranscript(turn, cancellationToken);
            }
            return new RealtimeTranscriptionResult("immediate-session", [turn]);
        }
    }

    private sealed class RecordingDispatcher : IHostTaskExecutionDispatcher
    {
        public List<TaskRequest> Admissions { get; } = [];

        public Task<AdmissionResult> AcceptAsync(
            TaskRequest request,
            string key,
            string fingerprint,
            TenantId tenant,
            PrincipalId principal,
            CancellationToken cancellationToken,
            HostTaskOrigin origin = HostTaskOrigin.NonInteractive)
        {
            Admissions.Add(request);
            return Task.FromResult(new AdmissionResult(ExecutionAdmissionStatus.Accepted, null));
        }

        public Task<TaskRecord?> CancelAsync(Ulid taskId, CancellationToken cancellationToken) => Task.FromResult<TaskRecord?>(null);
    }

    private sealed class NoOpExecutor : IHostTaskExecutor
    {
        public Task ExecuteAsync(HostTaskExecution task, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class AllowAllAuthorizer : IHostTaskExecutionAuthorizer
    {
        public Task AuthorizeAsync(HostTaskExecution task, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class TestWebSocketFeature(string[] requestedProtocols, WebSocket socket) : IHttpWebSocketFeature
    {
        public string[] RequestedProtocols { get; } = requestedProtocols;
        public bool IsWebSocketRequest => true;
        public string? AcceptedSubProtocol { get; private set; }
        public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context)
        {
            Assert.Contains(context.SubProtocol, RequestedProtocols);
            AcceptedSubProtocol = context.SubProtocol;
            return Task.FromResult(socket);
        }
    }

    private sealed class QueuedTestSocket(IEnumerable<(WebSocketMessageType Type, byte[] Data)> frames) : WebSocket
    {
        private readonly Queue<(WebSocketMessageType Type, byte[] Data)> _frames = new(frames);
        private WebSocketState _state = WebSocketState.Open;

        public ConcurrentQueue<string> SentText { get; } = new();
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => VoiceDuplexSessionHandler.SubProtocol;
        public override void Abort() => _state = WebSocketState.Aborted;
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) { _state = WebSocketState.Closed; return Task.CompletedTask; }
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) { _state = WebSocketState.CloseSent; return Task.CompletedTask; }
        public override void Dispose() => _state = WebSocketState.Closed;

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (_frames.Count == 0)
            {
                _state = WebSocketState.CloseReceived;
                return Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));
            }
            var (type, data) = _frames.Dequeue();
            data.CopyTo(buffer.Array!, buffer.Offset);
            return Task.FromResult(new WebSocketReceiveResult(data.Length, type, true));
        }

        public override ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            if (_frames.Count == 0)
            {
                _state = WebSocketState.CloseReceived;
                return ValueTask.FromResult(new ValueWebSocketReceiveResult(0, WebSocketMessageType.Close, true));
            }
            var (type, data) = _frames.Dequeue();
            data.CopyTo(buffer);
            return ValueTask.FromResult(new ValueWebSocketReceiveResult(data.Length, type, true));
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            if (messageType == WebSocketMessageType.Text)
            {
                SentText.Enqueue(Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count));
            }
            return Task.CompletedTask;
        }

        public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, WebSocketMessageFlags messageFlags, CancellationToken cancellationToken)
        {
            if (messageType == WebSocketMessageType.Text)
            {
                SentText.Enqueue(Encoding.UTF8.GetString(buffer.Span));
            }
            return ValueTask.CompletedTask;
        }
    }

    private sealed class InteractiveTestSocket : WebSocket
    {
        private readonly System.Threading.Channels.Channel<(WebSocketMessageType Type, byte[] Data)> _incoming =
            System.Threading.Channels.Channel.CreateUnbounded<(WebSocketMessageType, byte[])>();
        private readonly ConcurrentQueue<string> _sentText = new();
        private WebSocketState _state = WebSocketState.Open;

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => VoiceDuplexSessionHandler.SubProtocol;

        public void EnqueueText(string text) => _incoming.Writer.TryWrite((WebSocketMessageType.Text, Encoding.UTF8.GetBytes(text)));
        public void EnqueueBinary(byte[] data) => _incoming.Writer.TryWrite((WebSocketMessageType.Binary, data));

        public async Task<string?> WaitForSentTextAsync(Func<string, bool> predicate, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                foreach (var item in _sentText)
                {
                    if (predicate(item))
                        return item;
                }
                await Task.Delay(10);
            }
            return null;
        }

        public override void Abort() { _state = WebSocketState.Aborted; _incoming.Writer.TryComplete(); }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) { _state = WebSocketState.Closed; _incoming.Writer.TryComplete(); return Task.CompletedTask; }
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) { _state = WebSocketState.CloseSent; return Task.CompletedTask; }
        public override void Dispose() { _state = WebSocketState.Closed; _incoming.Writer.TryComplete(); }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (!await _incoming.Reader.WaitToReadAsync(cancellationToken))
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            var (type, data) = await _incoming.Reader.ReadAsync(cancellationToken);
            data.CopyTo(buffer.Array!, buffer.Offset);
            return new WebSocketReceiveResult(data.Length, type, true);
        }

        public override async ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            if (!await _incoming.Reader.WaitToReadAsync(cancellationToken))
                return new ValueWebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            var (type, data) = await _incoming.Reader.ReadAsync(cancellationToken);
            data.CopyTo(buffer);
            return new ValueWebSocketReceiveResult(data.Length, type, true);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            if (messageType == WebSocketMessageType.Text)
                _sentText.Enqueue(Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count));
            return Task.CompletedTask;
        }

        public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, WebSocketMessageFlags messageFlags, CancellationToken cancellationToken)
        {
            if (messageType == WebSocketMessageType.Text)
                _sentText.Enqueue(Encoding.UTF8.GetString(buffer.Span));
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FaultOnSendSocket(IEnumerable<(WebSocketMessageType Type, byte[] Data)> frames) : WebSocket
    {
        private readonly Queue<(WebSocketMessageType Type, byte[] Data)> _frames = new(frames);
        private WebSocketState _state = WebSocketState.Open;

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => _state;
        public override string? SubProtocol => VoiceDuplexSessionHandler.SubProtocol;
        public override void Abort() => _state = WebSocketState.Aborted;
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) { _state = WebSocketState.Closed; return Task.CompletedTask; }
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) { _state = WebSocketState.CloseSent; return Task.CompletedTask; }
        public override void Dispose() => _state = WebSocketState.Closed;

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (_frames.Count > 0)
            {
                var (type, data) = _frames.Dequeue();
                data.CopyTo(buffer.Array!, buffer.Offset);
                return new WebSocketReceiveResult(data.Length, type, true);
            }
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
        }

        public override async ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            if (_frames.Count > 0)
            {
                var (type, data) = _frames.Dequeue();
                data.CopyTo(buffer);
                return new ValueWebSocketReceiveResult(data.Length, type, true);
            }
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new ValueWebSocketReceiveResult(0, WebSocketMessageType.Close, true);
        }

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            throw new WebSocketException("simulated_host_send_failure");

        public override ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType messageType, WebSocketMessageFlags messageFlags, CancellationToken cancellationToken) =>
            throw new WebSocketException("simulated_host_send_failure");
    }
}
