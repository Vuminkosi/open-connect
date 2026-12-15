using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Speech;
using OpenConnect.Hosting.AspNetCore;
using OpenConnect.Hosting.AspNetCore.Execution;
using OpenConnect.Hosting.AspNetCore.Streaming;
using Xunit;

namespace OpenConnect.Hosting.Tests;

public sealed class VoiceRealtimeHardeningTests
{
    [Fact]
    public async Task ForeignOrigin_IsRejectedWith403_WhenSessionWebSocketOptionsAllowedOriginsConfigured()
    {
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var sessions = new InMemorySessionStore();
        var session = sessions.Create(tenant, principal);

        using var services = new ServiceCollection()
            .AddSingleton(sessions)
            .Configure<SessionWebSocketOptions>(o =>
            {
                o.AllowedOrigins = ["https://trusted.example.test"];
                o.AllowMissingOrigin = false;
            })
            .BuildServiceProvider();

        var webSockets = new FakeWebSocketManager();
        var context = CreateAuthenticatedWebSocketContext(services, tenant, principal, webSockets, origin: "https://evil.example.test");

        await VoiceRealtimeWebSocketHandler.HandleAsync(context, session.Id.Value.ToString(), CancellationToken.None);

        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        Assert.False(webSockets.Accepted);
    }

    [Fact]
    public async Task MissingOrigin_HonorsAllowMissingOriginSetting()
    {
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var sessions = new InMemorySessionStore();
        var session = sessions.Create(tenant, principal);

        using var services = new ServiceCollection()
            .AddSingleton(sessions)
            .Configure<SessionWebSocketOptions>(o =>
            {
                o.AllowedOrigins = ["https://trusted.example.test"];
                o.AllowMissingOrigin = false;
            })
            .BuildServiceProvider();

        var webSockets = new FakeWebSocketManager();
        var context = CreateAuthenticatedWebSocketContext(services, tenant, principal, webSockets, origin: null);

        await VoiceRealtimeWebSocketHandler.HandleAsync(context, session.Id.Value.ToString(), CancellationToken.None);

        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        Assert.False(webSockets.Accepted);
    }

    [Fact]
    public async Task HandshakeTimeout_ClosesCleanlyWithoutCallingProvider()
    {
        var sttClient = new FakeRealtimeSpeechToTextClient();
        using var services = new ServiceCollection()
            .AddSingleton(new VoiceRealtimeTimeouts
            {
                HandshakeTimeout = TimeSpan.FromMilliseconds(40),
                IdleTimeout = TimeSpan.FromSeconds(5),
                MaxSessionDuration = TimeSpan.FromSeconds(30)
            })
            .BuildServiceProvider();

        using var browser = new HangingSocket();
        await VoiceRealtimeWebSocketHandler.HandleSdkSpeechToTextAsync(
            browser,
            sttClient,
            new DefaultHttpContext { RequestServices = services },
            Ulid.NewUlid().ToString(),
            Ulid.NewUlid(),
            Ulid.NewUlid(),
            CancellationToken.None);

        Assert.Equal(WebSocketCloseStatus.PolicyViolation, browser.ClosedStatus);
        Assert.Equal("handshake_timeout", browser.ClosedReason);
        Assert.False(sttClient.WasCalled);
    }

    [Fact]
    public async Task FragmentedHandshake_IsReassembledAndAccepted_AndOversizeHandshakeClosesCleanly()
    {
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var sessionId = Ulid.NewUlid().ToString();
        var captureId = Guid.NewGuid().ToString();
        var handshakeJson = JsonSerializer.Serialize(new
        {
            sessionId,
            captureId,
            speechEpoch = 1,
            sampleRate = 24000,
            channels = 1,
            bitsPerSample = 16
        });
        var handshakeBytes = Encoding.UTF8.GetBytes(handshakeJson);
        var mid = handshakeBytes.Length / 2;

        var sttClient = new FakeRealtimeSpeechToTextClient();
        using var browser = new ChunkedSocket(
        [
            (WebSocketMessageType.Text, handshakeBytes[..mid], false),
            (WebSocketMessageType.Text, handshakeBytes[mid..], true),
            (WebSocketMessageType.Text, Encoding.UTF8.GetBytes("""{"type":"endStream"}"""), true)
        ]);

        await VoiceRealtimeWebSocketHandler.HandleSdkSpeechToTextAsync(
            browser,
            sttClient,
            new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() },
            sessionId,
            tenant.Value,
            principal.Value,
            CancellationToken.None);

        Assert.True(sttClient.WasCalled);
        Assert.Contains(browser.SentMessages, m => m.Contains("\"type\":\"session\"", StringComparison.Ordinal));

        // Oversize handshake (> 4096 bytes) closes with MessageTooBig without invoking provider.
        var sttClient2 = new FakeRealtimeSpeechToTextClient();
        using var oversizeBrowser = new ChunkedSocket(
        [
            (WebSocketMessageType.Text, new byte[3000], false),
            (WebSocketMessageType.Text, new byte[2000], true)
        ]);
        await VoiceRealtimeWebSocketHandler.HandleSdkSpeechToTextAsync(
            oversizeBrowser,
            sttClient2,
            new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() },
            sessionId,
            tenant.Value,
            principal.Value,
            CancellationToken.None);

        Assert.Equal(WebSocketCloseStatus.MessageTooBig, oversizeBrowser.ClosedStatus);
        Assert.Equal("handshake_too_large", oversizeBrowser.ClosedReason);
        Assert.False(sttClient2.WasCalled);
    }

    [Fact]
    public async Task FragmentedProviderTextFrame_IsReassembledAndAdmitted()
    {
        const string secretTranscript = "sensitive spoken command alpha-42";
        var payload = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { text = secretTranscript, final = true }));
        var cut = payload.Length / 2;

        var dispatcher = new RecordingDispatcher();
        var logger = new RecordingLogger();
        using var services = CreateDispatchServices(dispatcher).BuildServiceProvider();
        using var worker = new ChunkedSocket(
        [
            (WebSocketMessageType.Text, payload[..cut], false),
            (WebSocketMessageType.Text, payload[cut..], true)
        ]);
        using var browser = new ChunkedSocket([]);

        await VoiceRealtimeWebSocketHandler.RelayWorkerToBrowserAsync(
            worker,
            browser,
            new DefaultHttpContext { RequestServices = services },
            Ulid.NewUlid().ToString(),
            Guid.NewGuid().ToString(),
            1,
            Ulid.NewUlid(),
            Ulid.NewUlid(),
            CancellationToken.None,
            logger);

        var admission = Assert.Single(dispatcher.Admissions);
        Assert.Equal(secretTranscript, admission.Request.Message);
        Assert.DoesNotContain(logger.Messages, m => m.Contains(secretTranscript, StringComparison.Ordinal));
    }

    [Fact]
    public async Task OversizeProviderTextFrame_ClosesCleanlyAndStillAdmitsBestFinalTranscript()
    {
        const string bestTranscript = "book dentist appointment tomorrow";
        var finalFrame = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { text = bestTranscript, final = true }));
        var oversizedChunk = Encoding.UTF8.GetBytes(new string('a', 60 * 1024));

        var dispatcher = new RecordingDispatcher();
        var logger = new RecordingLogger();
        using var services = CreateDispatchServices(dispatcher).BuildServiceProvider();
        using var worker = new ChunkedSocket(
        [
            (WebSocketMessageType.Text, finalFrame, true),
            (WebSocketMessageType.Text, oversizedChunk, false),
            (WebSocketMessageType.Text, oversizedChunk, true)
        ]);
        using var browser = new ChunkedSocket([]);

        await VoiceRealtimeWebSocketHandler.RelayWorkerToBrowserAsync(
            worker,
            browser,
            new DefaultHttpContext { RequestServices = services },
            Ulid.NewUlid().ToString(),
            Guid.NewGuid().ToString(),
            1,
            Ulid.NewUlid(),
            Ulid.NewUlid(),
            CancellationToken.None,
            logger);

        Assert.Equal(WebSocketCloseStatus.MessageTooBig, browser.ClosedStatus);
        Assert.Equal("provider_message_too_large", browser.ClosedReason);
        var admission = Assert.Single(dispatcher.Admissions);
        Assert.Equal(bestTranscript, admission.Request.Message);
        Assert.DoesNotContain(logger.Messages, m => m.Contains(bestTranscript, StringComparison.Ordinal));
    }

    [Fact]
    public async Task InvalidJsonProviderFrame_ClosesCleanlyAndStillAdmitsBestFinalTranscript()
    {
        const string bestTranscript = "schedule team sync";
        var finalFrame = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { text = bestTranscript, final = true }));
        var badJson = Encoding.UTF8.GetBytes("{not-valid-json");

        var dispatcher = new RecordingDispatcher();
        var logger = new RecordingLogger();
        using var services = CreateDispatchServices(dispatcher).BuildServiceProvider();
        using var worker = new ChunkedSocket(
        [
            (WebSocketMessageType.Text, finalFrame, true),
            (WebSocketMessageType.Text, badJson, true)
        ]);
        using var browser = new ChunkedSocket([]);

        await VoiceRealtimeWebSocketHandler.RelayWorkerToBrowserAsync(
            worker,
            browser,
            new DefaultHttpContext { RequestServices = services },
            Ulid.NewUlid().ToString(),
            Guid.NewGuid().ToString(),
            1,
            Ulid.NewUlid(),
            Ulid.NewUlid(),
            CancellationToken.None,
            logger);

        Assert.Equal(WebSocketCloseStatus.InvalidPayloadData, browser.ClosedStatus);
        Assert.Equal("invalid_provider_message", browser.ClosedReason);
        var admission = Assert.Single(dispatcher.Admissions);
        Assert.Equal(bestTranscript, admission.Request.Message);
        Assert.DoesNotContain(logger.Messages, m => m.Contains(bestTranscript, StringComparison.Ordinal));
    }

    [Fact]
    public async Task IdleTimeoutInWorkerRelay_ClosesCleanlyAndStillAdmitsBestFinalTranscript()
    {
        const string bestTranscript = "summarize quarterly notes";
        var finalFrame = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { text = bestTranscript, final = true }));

        var dispatcher = new RecordingDispatcher();
        var logger = new RecordingLogger();
        using var services = CreateDispatchServices(dispatcher)
            .AddSingleton(new VoiceRealtimeTimeouts
            {
                HandshakeTimeout = TimeSpan.FromSeconds(5),
                IdleTimeout = TimeSpan.FromMilliseconds(40),
                MaxSessionDuration = TimeSpan.FromSeconds(30)
            })
            .BuildServiceProvider();
        using var worker = new ChunkedSocket(
            [(WebSocketMessageType.Text, finalFrame, true)],
            hangAfterExhausted: true);
        using var browser = new ChunkedSocket([]);

        await VoiceRealtimeWebSocketHandler.RelayWorkerToBrowserAsync(
            worker,
            browser,
            new DefaultHttpContext { RequestServices = services },
            Ulid.NewUlid().ToString(),
            Guid.NewGuid().ToString(),
            1,
            Ulid.NewUlid(),
            Ulid.NewUlid(),
            CancellationToken.None,
            logger);

        Assert.Equal(WebSocketCloseStatus.PolicyViolation, browser.ClosedStatus);
        Assert.Equal("idle_timeout", browser.ClosedReason);
        var admission = Assert.Single(dispatcher.Admissions);
        Assert.Equal(bestTranscript, admission.Request.Message);
        Assert.DoesNotContain(logger.Messages, m => m.Contains(bestTranscript, StringComparison.Ordinal));
    }

    [Fact]
    public async Task MissingDispatcher_DoesNotConsumeTurnKey_AndDedupeScopesByTenantAndPrincipal()
    {
        var dedupeStore = new BoundedTurnDedupeStore(maxEntries: 64, ttl: TimeSpan.FromMinutes(10));
        var sessionId = Ulid.NewUlid().ToString();
        var captureId = Guid.NewGuid().ToString();
        var tenantA = Ulid.NewUlid();
        var tenantB = Ulid.NewUlid();
        var principal = Ulid.NewUlid();

        // 1. Missing dispatcher -> returns false and does NOT consume the turn key.
        using (var missingServices = new ServiceCollection().AddSingleton(dedupeStore).BuildServiceProvider())
        {
            var result = await VoiceRealtimeWebSocketHandler.AdmitFinalTranscriptAsync(
                new DefaultHttpContext { RequestServices = missingServices },
                sessionId,
                captureId,
                1,
                "first attempt",
                tenantA,
                principal,
                CancellationToken.None,
                connectionId: null);
            Assert.False(result);
            Assert.Equal(0, dedupeStore.Count);
        }

        // 2. With dispatcher registered -> same turn key succeeds once, duplicate is suppressed,
        //    and another tenant with the same captureId/speechEpoch is NOT blocked.
        var dispatcher = new RecordingDispatcher();
        using var readyServices = CreateDispatchServices(dispatcher)
            .AddSingleton(dedupeStore)
            .BuildServiceProvider();
        var httpContext = new DefaultHttpContext { RequestServices = readyServices };

        Assert.True(await VoiceRealtimeWebSocketHandler.AdmitFinalTranscriptAsync(
            httpContext, sessionId, captureId, 1, "first attempt", tenantA, principal, CancellationToken.None, null));
        Assert.True(await VoiceRealtimeWebSocketHandler.AdmitFinalTranscriptAsync(
            httpContext, sessionId, captureId, 1, "duplicate attempt", tenantA, principal, CancellationToken.None, null));
        Assert.True(await VoiceRealtimeWebSocketHandler.AdmitFinalTranscriptAsync(
            httpContext, sessionId, captureId, 1, "other tenant attempt", tenantB, principal, CancellationToken.None, null));

        Assert.Equal(2, dispatcher.Admissions.Count);
        Assert.Equal(2, dedupeStore.Count);
    }

    [Fact]
    public void BoundedTurnDedupeStore_NeverExceedsMaxEntries_AndEvictsExpiredEntries()
    {
        var store = new BoundedTurnDedupeStore(maxEntries: 16, ttl: TimeSpan.FromMinutes(5));
        var start = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

        for (var i = 0; i < 100; i++)
        {
            store.Record($"turn-{i}", start.AddSeconds(i));
            Assert.True(store.Count <= 16);
        }

        Assert.Equal(16, store.Count);
        Assert.False(store.TryContains("turn-0", start.AddSeconds(99)));
        Assert.True(store.TryContains("turn-99", start.AddSeconds(99)));

        // Advance past TTL -> expired entries evicted.
        Assert.False(store.TryContains("turn-99", start.AddMinutes(10)));
        Assert.Equal(0, store.Count);
    }

    private static DefaultHttpContext CreateAuthenticatedWebSocketContext(
        IServiceProvider services,
        TenantId tenant,
        PrincipalId principal,
        FakeWebSocketManager webSockets,
        string? origin)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Features.Set<IHttpWebSocketFeature>(webSockets);
        if (origin is not null)
            context.Request.Headers["Origin"] = origin;
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("tenant_id", tenant.Value.ToString()),
            new Claim(ClaimTypes.NameIdentifier, principal.Value.ToString())
        ], "TestAuth"));
        return context;
    }

    private static ServiceCollection CreateDispatchServices(RecordingDispatcher dispatcher)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IHostTaskExecutionDispatcher>(dispatcher);
        services.AddSingleton<IHostTaskExecutor, NoOpExecutor>();
        services.AddSingleton<IHostTaskExecutionAuthorizer, NoOpAuthorizer>();
        return services;
    }

    private sealed class FakeWebSocketManager : IHttpWebSocketFeature
    {
        public bool IsWebSocketRequest => true;
        public bool Accepted { get; private set; }
        public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context)
        {
            Accepted = true;
            return Task.FromResult<WebSocket>(new ChunkedSocket([]));
        }
    }

    private sealed class HangingSocket : WebSocket
    {
        public WebSocketCloseStatus? ClosedStatus { get; private set; }
        public string? ClosedReason { get; private set; }
        public override WebSocketCloseStatus? CloseStatus => ClosedStatus;
        public override string? CloseStatusDescription => ClosedReason;
        public override WebSocketState State => ClosedStatus is null ? WebSocketState.Open : WebSocketState.Closed;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            ClosedStatus = closeStatus;
            ClosedReason = statusDescription;
            return Task.CompletedTask;
        }
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }
        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
        }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class ChunkedSocket(
        IEnumerable<(WebSocketMessageType Type, byte[] Data, bool EndOfMessage)> frames,
        bool hangAfterExhausted = false) : WebSocket
    {
        private readonly Queue<(WebSocketMessageType Type, byte[] Data, bool EndOfMessage)> _frames = new(frames);
        public List<string> SentMessages { get; } = [];
        public WebSocketCloseStatus? ClosedStatus { get; private set; }
        public string? ClosedReason { get; private set; }
        public override WebSocketCloseStatus? CloseStatus => ClosedStatus;
        public override string? CloseStatusDescription => ClosedReason;
        public override WebSocketState State => ClosedStatus is null ? WebSocketState.Open : WebSocketState.Closed;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            ClosedStatus = closeStatus;
            ClosedReason = statusDescription;
            return Task.CompletedTask;
        }
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }
        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            if (!_frames.TryDequeue(out var frame))
            {
                if (hangAfterExhausted)
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            }
            frame.Data.CopyTo(buffer.AsSpan());
            return new WebSocketReceiveResult(frame.Data.Length, frame.Type, frame.EndOfMessage);
        }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            if (messageType == WebSocketMessageType.Text)
                SentMessages.Add(Encoding.UTF8.GetString(buffer));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeRealtimeSpeechToTextClient : IRealtimeSpeechToTextClient
    {
        public bool IsConfigured => true;
        public bool WasCalled { get; private set; }
        public async Task<RealtimeTranscriptionResult> TranscribePcmAsync(
            Stream pcm24kMono16Bit,
            CancellationToken cancellationToken = default,
            Func<RealtimePartialTranscript, CancellationToken, ValueTask>? onPartialTranscript = null,
            Func<RealtimeTranscriptTurn, CancellationToken, ValueTask>? onFinalTranscript = null)
        {
            WasCalled = true;
            var buf = new byte[1024];
            while (await pcm24kMono16Bit.ReadAsync(buf, cancellationToken) > 0)
            {
            }
            return new RealtimeTranscriptionResult("sdk-session", []);
        }
    }

    private sealed class RecordingDispatcher : IHostTaskExecutionDispatcher
    {
        public List<(TaskRequest Request, string Key, HostTaskOrigin Origin)> Admissions { get; } = [];
        public Task<AdmissionResult> AcceptAsync(TaskRequest request, string key, string fingerprint, TenantId tenant,
            PrincipalId principal, CancellationToken cancellationToken, HostTaskOrigin origin = HostTaskOrigin.NonInteractive)
        {
            Admissions.Add((request, key, origin));
            return Task.FromResult(new AdmissionResult(ExecutionAdmissionStatus.Accepted, null));
        }
        public Task<TaskRecord?> CancelAsync(Ulid taskId, CancellationToken cancellationToken) => Task.FromResult<TaskRecord?>(null);
    }

    private sealed class NoOpExecutor : IHostTaskExecutor
    {
        public Task ExecuteAsync(HostTaskExecution task, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class NoOpAuthorizer : IHostTaskExecutionAuthorizer
    {
        public Task AuthorizeAsync(HostTaskExecution task, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }
}
