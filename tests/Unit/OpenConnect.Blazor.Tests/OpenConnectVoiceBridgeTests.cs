using System.Net;
using System.Net.WebSockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using OpenConnect.Abstractions;
using OpenConnect.Components.Blazor.Voice;
using Xunit;

namespace OpenConnect.Blazor.Tests;

public sealed class OpenConnectVoiceBridgeTests
{
    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _utcNow = initialUtc;
        public override DateTimeOffset GetUtcNow() => _utcNow;
        public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
    }

    [Fact]
    public void Options_Validate_EnforcesRollingBudgetBounds()
    {
        var valid = new OpenConnectVoiceBridgeOptions
        {
            GatewayBaseAddress = new Uri("http://127.0.0.1:5000"),
            MaxFrameBytes = 96 * 1024,
            MaxRollingSessionAudioBytes = 64L * 1024 * 1024,
            RollingSessionWindowSeconds = 300
        };
        valid.Validate();

        var tooSmallBudget = new OpenConnectVoiceBridgeOptions
        {
            GatewayBaseAddress = new Uri("http://127.0.0.1:5000"),
            MaxRollingSessionAudioBytes = 512
        };
        Assert.Throws<InvalidOperationException>(() => tooSmallBudget.Validate());

        var tooLargeWindow = new OpenConnectVoiceBridgeOptions
        {
            GatewayBaseAddress = new Uri("http://127.0.0.1:5000"),
            RollingSessionWindowSeconds = 7200
        };
        Assert.Throws<InvalidOperationException>(() => tooLargeWindow.Validate());
    }

    [Theory]
    [InlineData(false, "http://gateway.example:8098", false)]
    [InlineData(true, "http://gateway.example:8098", true)]
    [InlineData(true, "https://gateway.example:8098", true)]
    [InlineData(true, "http://127.0.0.1:5000", true)]
    public void Options_Validate_AllowsNonLoopbackHttpOnlyWhenExplicitlyOptedIn(bool allowInsecureHttp, string gateway, bool valid)
    {
        var options = new OpenConnectVoiceBridgeOptions
        {
            GatewayBaseAddress = new Uri(gateway),
            AllowInsecureHttp = allowInsecureHttp
        };

        if (valid)
            options.Validate();
        else
            Assert.Throws<InvalidOperationException>(() => options.Validate());
    }

    [Theory]
    [InlineData("http://user:pass@gateway.example/")]
    [InlineData("gateway.example/relative")]
    public void Options_Validate_RejectsInvalidGatewaysEvenWhenInsecureHttpAllowed(string gateway)
    {
        var options = new OpenConnectVoiceBridgeOptions
        {
            GatewayBaseAddress = new Uri(gateway, UriKind.RelativeOrAbsolute),
            AllowInsecureHttp = true
        };

        Assert.Throws<InvalidOperationException>(() => options.Validate());
    }

    [Fact]
    public void RollingAudioBudget_EvictsExpiredEntriesAfterWindow()
    {
        var clock = new MutableTimeProvider(new DateTimeOffset(2026, 11, 24, 10, 0, 0, TimeSpan.Zero));
        var budget = new OpenConnectVoiceBridge.RollingAudioBudget(
            maxBytes: 4096,
            window: TimeSpan.FromSeconds(10),
            timeProvider: clock);

        Assert.True(budget.TryConsume(2048));
        Assert.True(budget.TryConsume(2048));
        Assert.Equal(4096, budget.CurrentBytes);
        Assert.False(budget.TryConsume(1));

        // Advance past the 10-second rolling window; budget refreshes cleanly without killing persistent session.
        clock.Advance(TimeSpan.FromSeconds(11));
        Assert.True(budget.TryConsume(3072));
        Assert.Equal(3072, budget.CurrentBytes);
    }

    [Fact]
    public async Task InvokeAsync_RejectsUnsupportedSubProtocolWith403()
    {
        var sessionId = Ulid.NewUlid().ToString();
        var tickets = new OpenConnectVoiceTicketStore();
        var ticket = tickets.Issue(sessionId, "secret-token");
        var bridge = new OpenConnectVoiceBridge(tickets, new OpenConnectVoiceBridgeOptions
        {
            GatewayBaseAddress = new Uri("http://127.0.0.1:5000")
        });

        var context = new DefaultHttpContext();
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("127.0.0.1", 5001);
        context.Request.Path = $"{OpenConnectVoiceBridge.RoutePrefix}{sessionId}";
        context.Request.Headers.Origin = "http://127.0.0.1:5001";
        context.Features.Set<IHttpWebSocketFeature>(new StubWebSocketFeature(["openconnect.voice.v99", $"oc-ticket.{ticket}"]));

        await bridge.InvokeAsync(context, _ => Task.CompletedTask);

        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Theory]
    [InlineData(OpenConnectVoiceBridge.VoiceSubProtocol)]
    [InlineData(OpenConnectVoiceBridge.VoiceV2SubProtocol)]
    public async Task InvokeAsync_ForwardsNegotiatedSubProtocolAndRelaysFrames(string requestedSubProtocol)
    {
        string? upstreamObservedSubProtocol = null;
        string? upstreamAuthHeader = null;

        // 1. Start minimal loopback upstream gateway
        var upstreamBuilder = WebApplication.CreateSlimBuilder();
        upstreamBuilder.Logging.ClearProviders();
        upstreamBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var upstreamApp = upstreamBuilder.Build();
        upstreamApp.UseWebSockets();
        upstreamApp.Map($"{OpenConnectVoiceBridge.RoutePrefix}{{sessionId}}", async context =>
        {
            upstreamAuthHeader = context.Request.Headers.Authorization.ToString();
            upstreamObservedSubProtocol = context.WebSockets.WebSocketRequestedProtocols.FirstOrDefault();
            using var ws = await context.WebSockets.AcceptWebSocketAsync(upstreamObservedSubProtocol);
            var buf = new byte[4096];
            while (ws.State == WebSocketState.Open)
            {
                var received = await ws.ReceiveAsync(buf, context.RequestAborted);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", context.RequestAborted);
                    break;
                }

                await ws.SendAsync(buf.AsMemory(0, received.Count), received.MessageType, received.EndOfMessage, context.RequestAborted);
            }
        });
        await upstreamApp.StartAsync();
        var upstreamAddress = new Uri(upstreamApp.Urls.Single());

        // 2. Start minimal loopback Blazor host with OpenConnectVoiceBridge
        var tickets = new OpenConnectVoiceTicketStore();
        var bridgeBuilder = WebApplication.CreateSlimBuilder();
        bridgeBuilder.Logging.ClearProviders();
        bridgeBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var bridgeApp = bridgeBuilder.Build();
        bridgeApp.UseWebSockets();
        var bridge = new OpenConnectVoiceBridge(tickets, new OpenConnectVoiceBridgeOptions
        {
            GatewayBaseAddress = upstreamAddress,
            MaxFrameBytes = 96 * 1024,
            MaxRollingSessionAudioBytes = 4 * 1024 * 1024,
            RollingSessionWindowSeconds = 60
        });
        bridgeApp.Use((ctx, next) => bridge.InvokeAsync(ctx, next));
        await bridgeApp.StartAsync();
        var bridgeAddress = new Uri(bridgeApp.Urls.Single());

        // 3. Connect as browser with ticket + requested subprotocol
        var sessionId = Ulid.NewUlid().ToString();
        var ticket = tickets.Issue(sessionId, "gateway-bearer-token");
        using var client = new ClientWebSocket();
        client.Options.AddSubProtocol(requestedSubProtocol);
        client.Options.AddSubProtocol($"{OpenConnectVoiceBridge.TicketSubProtocolPrefix}{ticket}");
        client.Options.SetRequestHeader("Origin", $"{bridgeAddress.Scheme}://{bridgeAddress.Authority}");

        var wsUri = new Uri($"ws://{bridgeAddress.Authority}{OpenConnectVoiceBridge.RoutePrefix}{sessionId}");
        await client.ConnectAsync(wsUri, CancellationToken.None);

        Assert.Equal(requestedSubProtocol, client.SubProtocol);
        Assert.Equal(requestedSubProtocol, upstreamObservedSubProtocol);
        Assert.Equal("Bearer gateway-bearer-token", upstreamAuthHeader);

        var payload = new byte[] { 0x4F, 0x43, 0x02, 0x01, 1, 2, 3, 4 };
        await client.SendAsync(payload, WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None);
        var reply = new byte[64];
        var result = await client.ReceiveAsync(reply, CancellationToken.None);
        Assert.Equal(WebSocketMessageType.Binary, result.MessageType);
        Assert.Equal(payload, reply[..result.Count]);

        using var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        if (client.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            await client.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", closeCts.Token);
        }

        await bridgeApp.StopAsync(closeCts.Token);
        await upstreamApp.StopAsync(closeCts.Token);
    }

    [Fact]
    public async Task InvokeAsync_RejectsWrongOriginWith403()
    {
        var sessionId = Ulid.NewUlid().ToString();
        var tickets = new OpenConnectVoiceTicketStore();
        var ticket = tickets.Issue(sessionId, "secret-token");
        var bridge = CreateLoopbackBridge(tickets);

        var context = CreateHttpContext(
            scheme: "http",
            host: new HostString("127.0.0.1", 5001),
            sessionId: sessionId,
            origin: "https://evil.example",
            protocols: [OpenConnectVoiceBridge.VoiceSubProtocol, $"{OpenConnectVoiceBridge.TicketSubProtocolPrefix}{ticket}"]);

        await bridge.InvokeAsync(context, _ => Task.CompletedTask);

        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_RejectsWrongSessionIdWith403()
    {
        var issuedSession = Ulid.NewUlid().ToString();
        var differentSession = Ulid.NewUlid().ToString();
        var tickets = new OpenConnectVoiceTicketStore();
        var ticket = tickets.Issue(issuedSession, "secret-token");
        var bridge = CreateLoopbackBridge(tickets);

        var context = CreateHttpContext(
            scheme: "http",
            host: new HostString("127.0.0.1", 5001),
            sessionId: differentSession,
            origin: "http://127.0.0.1:5001",
            protocols: [OpenConnectVoiceBridge.VoiceSubProtocol, $"{OpenConnectVoiceBridge.TicketSubProtocolPrefix}{ticket}"]);

        await bridge.InvokeAsync(context, _ => Task.CompletedTask);

        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_RejectsTicketReplayWith403()
    {
        var sessionId = Ulid.NewUlid().ToString();
        var tickets = new OpenConnectVoiceTicketStore();
        var ticket = tickets.Issue(sessionId, "secret-token");
        Assert.True(tickets.TryConsume(ticket, sessionId, out _));
        var bridge = CreateLoopbackBridge(tickets);

        var context = CreateHttpContext(
            scheme: "http",
            host: new HostString("127.0.0.1", 5001),
            sessionId: sessionId,
            origin: "http://127.0.0.1:5001",
            protocols: [OpenConnectVoiceBridge.VoiceSubProtocol, $"{OpenConnectVoiceBridge.TicketSubProtocolPrefix}{ticket}"]);

        await bridge.InvokeAsync(context, _ => Task.CompletedTask);

        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_RejectsNonHttpsNonLoopbackWith403()
    {
        var sessionId = Ulid.NewUlid().ToString();
        var tickets = new OpenConnectVoiceTicketStore();
        var ticket = tickets.Issue(sessionId, "secret-token");
        var bridge = CreateLoopbackBridge(tickets);

        var context = CreateHttpContext(
            scheme: "http",
            host: new HostString("app.example.com", 80),
            sessionId: sessionId,
            origin: "http://app.example.com:80",
            protocols: [OpenConnectVoiceBridge.VoiceSubProtocol, $"{OpenConnectVoiceBridge.TicketSubProtocolPrefix}{ticket}"]);

        await bridge.InvokeAsync(context, _ => Task.CompletedTask);

        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
    }

    [Fact]
    public async Task InvokeAsync_V1AudioCap_ClosesBrowserAndUpstreamWithPolicyViolation1008()
    {
        var upstreamClose = new TaskCompletionSource<(WebSocketCloseStatus? Status, string? Description)>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await StartLoopbackHarnessAsync(
            new OpenConnectVoiceBridgeOptions
            {
                MaxFrameBytes = 2048,
                MaxAudioBytes = 1024
            },
            upstreamClose);

        using var client = await harness.ConnectAsync(OpenConnectVoiceBridge.VoiceSubProtocol);
        await client.SendAsync(new byte[600], WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None);
        var echo = new byte[1024];
        var first = await client.ReceiveAsync(echo, CancellationToken.None);
        Assert.Equal(600, first.Count);

        // Second chunk pushes cumulative v1 binary bytes to 1200 > 1024.
        await client.SendAsync(new byte[600], WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var closeResult = await client.ReceiveAsync(echo, cts.Token);
        Assert.Equal(WebSocketMessageType.Close, closeResult.MessageType);
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, closeResult.CloseStatus);
        Assert.Equal("Voice audio limit exceeded.", closeResult.CloseStatusDescription);

        var upstreamClosed = await upstreamClose.Task.WaitAsync(cts.Token);
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, upstreamClosed.Status);
    }

    [Fact]
    public async Task InvokeAsync_V2FrameExactlyAtMaxFrameBytes_AcceptedForSingleAndMultiChunk()
    {
        await using var harness = await StartLoopbackHarnessAsync(
            new OpenConnectVoiceBridgeOptions
            {
                MaxFrameBytes = 1024,
                MaxRollingSessionAudioBytes = 64 * 1024,
                RollingSessionWindowSeconds = 60
            });

        using var client = await harness.ConnectAsync(OpenConnectVoiceBridge.VoiceV2SubProtocol);

        // Single-chunk message of exactly MaxFrameBytes (1024) must be accepted.
        var single = Enumerable.Repeat((byte)0x2A, 1024).ToArray();
        await client.SendAsync(single, WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None);
        var receivedSingle = await ReceiveFullMessageAsync(client);
        Assert.Equal(single, receivedSingle);

        // Multi-chunk message totaling exactly MaxFrameBytes (512 + 512) must be accepted.
        var part1 = Enumerable.Repeat((byte)0x11, 512).ToArray();
        var part2 = Enumerable.Repeat((byte)0x22, 512).ToArray();
        await client.SendAsync(part1, WebSocketMessageType.Binary, endOfMessage: false, CancellationToken.None);
        await client.SendAsync(part2, WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None);
        var receivedMulti = await ReceiveFullMessageAsync(client);
        Assert.Equal(1024, receivedMulti.Length);
        Assert.Equal(part1, receivedMulti[..512]);
        Assert.Equal(part2, receivedMulti[512..]);
    }

    [Fact]
    public async Task InvokeAsync_V2FrameExceedingMaxFrameBytes_ClosesWithMessageTooBig1009()
    {
        var upstreamClose = new TaskCompletionSource<(WebSocketCloseStatus? Status, string? Description)>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await StartLoopbackHarnessAsync(
            new OpenConnectVoiceBridgeOptions
            {
                MaxFrameBytes = 1024,
                MaxRollingSessionAudioBytes = 64 * 1024,
                RollingSessionWindowSeconds = 60
            },
            upstreamClose);

        using var client = await harness.ConnectAsync(OpenConnectVoiceBridge.VoiceV2SubProtocol);
        await client.SendAsync(new byte[1025], WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var closeResult = await client.ReceiveAsync(new byte[64], cts.Token);
        Assert.Equal(WebSocketMessageType.Close, closeResult.MessageType);
        Assert.Equal(WebSocketCloseStatus.MessageTooBig, closeResult.CloseStatus);
        Assert.Equal("Voice frame exceeds limit.", closeResult.CloseStatusDescription);

        var upstreamClosed = await upstreamClose.Task.WaitAsync(cts.Token);
        Assert.Equal(WebSocketCloseStatus.MessageTooBig, upstreamClosed.Status);
    }

    [Fact]
    public async Task InvokeAsync_V2RollingBudgetExceeded_ClosesWithPolicyViolation1008()
    {
        var upstreamClose = new TaskCompletionSource<(WebSocketCloseStatus? Status, string? Description)>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await StartLoopbackHarnessAsync(
            new OpenConnectVoiceBridgeOptions
            {
                MaxFrameBytes = 2048,
                MaxRollingSessionAudioBytes = 1024,
                RollingSessionWindowSeconds = 60
            },
            upstreamClose);

        using var client = await harness.ConnectAsync(OpenConnectVoiceBridge.VoiceV2SubProtocol);
        await client.SendAsync(new byte[600], WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None);
        var echoed = await ReceiveFullMessageAsync(client);
        Assert.Equal(600, echoed.Length);

        await client.SendAsync(new byte[600], WebSocketMessageType.Binary, endOfMessage: true, CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var closeResult = await client.ReceiveAsync(new byte[64], cts.Token);
        Assert.Equal(WebSocketMessageType.Close, closeResult.MessageType);
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, closeResult.CloseStatus);
        Assert.Equal("Rolling voice audio budget exceeded.", closeResult.CloseStatusDescription);

        var upstreamClosed = await upstreamClose.Task.WaitAsync(cts.Token);
        Assert.Equal(WebSocketCloseStatus.PolicyViolation, upstreamClosed.Status);
    }

    private static OpenConnectVoiceBridge CreateLoopbackBridge(OpenConnectVoiceTicketStore tickets) =>
        new(tickets, new OpenConnectVoiceBridgeOptions { GatewayBaseAddress = new Uri("http://127.0.0.1:5000") });

    private static DefaultHttpContext CreateHttpContext(
        string scheme,
        HostString host,
        string sessionId,
        string origin,
        IList<string> protocols)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = scheme;
        context.Request.Host = host;
        context.Request.Path = $"{OpenConnectVoiceBridge.RoutePrefix}{sessionId}";
        context.Request.Headers.Origin = origin;
        context.Features.Set<IHttpWebSocketFeature>(new StubWebSocketFeature(protocols));
        return context;
    }

    private static async Task<byte[]> ReceiveFullMessageAsync(ClientWebSocket client)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[2048];
        while (true)
        {
            var result = await client.ReceiveAsync(buffer, CancellationToken.None);
            Assert.NotEqual(WebSocketMessageType.Close, result.MessageType);
            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                return ms.ToArray();
        }
    }

    private static async Task<LoopbackBridgeHarness> StartLoopbackHarnessAsync(
        OpenConnectVoiceBridgeOptions bridgeOptions,
        TaskCompletionSource<(WebSocketCloseStatus? Status, string? Description)>? upstreamClose = null)
    {
        var upstreamBuilder = WebApplication.CreateSlimBuilder();
        upstreamBuilder.Logging.ClearProviders();
        upstreamBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        var upstreamApp = upstreamBuilder.Build();
        upstreamApp.UseWebSockets();
        upstreamApp.Map($"{OpenConnectVoiceBridge.RoutePrefix}{{sessionId}}", async context =>
        {
            var protocol = context.WebSockets.WebSocketRequestedProtocols.FirstOrDefault();
            using var ws = await context.WebSockets.AcceptWebSocketAsync(protocol);
            var buf = new byte[4096];
            while (ws.State == WebSocketState.Open)
            {
                var received = await ws.ReceiveAsync(buf, context.RequestAborted);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    upstreamClose?.TrySetResult((received.CloseStatus, received.CloseStatusDescription));
                    await ws.CloseOutputAsync(received.CloseStatus ?? WebSocketCloseStatus.NormalClosure, received.CloseStatusDescription ?? string.Empty, context.RequestAborted);
                    break;
                }

                await ws.SendAsync(buf.AsMemory(0, received.Count), received.MessageType, received.EndOfMessage, context.RequestAborted);
            }
        });
        await upstreamApp.StartAsync();
        var upstreamAddress = new Uri(upstreamApp.Urls.Single());

        bridgeOptions.GatewayBaseAddress = upstreamAddress;
        var tickets = new OpenConnectVoiceTicketStore();
        var bridgeBuilder = WebApplication.CreateSlimBuilder();
        bridgeBuilder.Logging.ClearProviders();
        bridgeBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        var bridgeApp = bridgeBuilder.Build();
        bridgeApp.UseWebSockets();
        var bridge = new OpenConnectVoiceBridge(tickets, bridgeOptions);
        bridgeApp.Use((ctx, next) => bridge.InvokeAsync(ctx, next));
        await bridgeApp.StartAsync();

        return new LoopbackBridgeHarness(upstreamApp, bridgeApp, tickets, new Uri(bridgeApp.Urls.Single()));
    }

    private sealed class LoopbackBridgeHarness(
        WebApplication upstreamApp,
        WebApplication bridgeApp,
        OpenConnectVoiceTicketStore tickets,
        Uri bridgeAddress) : IAsyncDisposable
    {
        public async Task<ClientWebSocket> ConnectAsync(string subProtocol)
        {
            var sessionId = Ulid.NewUlid().ToString();
            var ticket = tickets.Issue(sessionId, "gateway-bearer-token");
            var client = new ClientWebSocket();
            client.Options.AddSubProtocol(subProtocol);
            client.Options.AddSubProtocol($"{OpenConnectVoiceBridge.TicketSubProtocolPrefix}{ticket}");
            client.Options.SetRequestHeader("Origin", $"{bridgeAddress.Scheme}://{bridgeAddress.Authority}");
            await client.ConnectAsync(new Uri($"ws://{bridgeAddress.Authority}{OpenConnectVoiceBridge.RoutePrefix}{sessionId}"), CancellationToken.None);
            return client;
        }

        public async ValueTask DisposeAsync()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await bridgeApp.StopAsync(cts.Token);
            await upstreamApp.StopAsync(cts.Token);
            await bridgeApp.DisposeAsync();
            await upstreamApp.DisposeAsync();
        }
    }

    private sealed class StubWebSocketFeature(IList<string> requestedProtocols) : IHttpWebSocketFeature
    {
        public bool IsWebSocketRequest => true;
        public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context) =>
            throw new NotSupportedException("Should not accept rejected requests.");
        public IList<string> RequestedProtocols => requestedProtocols;
    }
}
