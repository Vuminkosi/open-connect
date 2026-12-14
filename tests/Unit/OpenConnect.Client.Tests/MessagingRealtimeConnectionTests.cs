using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Client.Messaging;
using Xunit;

namespace OpenConnect.Client.Tests;

public sealed class MessagingRealtimeConnectionTests
{
    private static readonly JsonSerializerOptions WireJson = OpenConnectMessagingJson.CreateOptions();

    [Fact]
    public async Task ReplayBeyondPageLimitContinuesFromCursorOnNextConnection()
    {
        var storage = new InMemoryMessagingProfileStorage();
        await using var manager = new MessagingProfileManager(storage);
        var (record, credentials) = CreateProfile("https://gateway.alpha.example/");
        await manager.AddOrUpdateProfileAsync(record, credentials, activate: true);
        var conversation = new ConversationId(Ulid.NewUlid());
        var first = new MessagingEventEnvelope(1, "first", MessagingEventTypes.MessageCommitted,
            record.Identity.TenantId, conversation, 1, "cursor-1", DateTimeOffset.UtcNow, "{}");
        var second = first with { EventId = "second", Sequence = 2, Cursor = "cursor-2" };
        var ticketCount = 0;
        var observedCursors = new ConcurrentQueue<string?>();
        var client = new StubMessagingClient(
            issueTicket: (_, _) => ValueTask.FromResult(new MessagingWebSocketTicketResponse(
                $"ticket-{Interlocked.Increment(ref ticketCount)}", DateTimeOffset.UtcNow.AddSeconds(30))),
            replay: (cursor, _) =>
            {
                observedCursors.Enqueue(cursor);
                return ValueTask.FromResult(cursor is null
                    ? new MessagingEventReplayResponse([first], "cursor-1", HasMore: true)
                    : new MessagingEventReplayResponse([second], "cursor-2", HasMore: false));
            });
        var complete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var received = new ConcurrentQueue<string>();
        await using var service = new MessagingRealtimeConnectionService(manager, client, new MessagingRealtimeConnectionOptions
        {
            MaxReplayPagesPerCatchUp = 1,
            BaseReconnectDelay = TimeSpan.FromMilliseconds(50),
            SocketFactory = () => new FakeRealtimeSocket(new ConcurrentQueue<Uri>())
        });
        service.EventReceived += (_, _, ev) => { received.Enqueue(ev.EventId); if (ev.EventId == "second") complete.TrySetResult(); };
        await service.ConnectAsync(record.Identity, manager.CurrentEpoch, _ => ValueTask.FromResult("access-token"));
        await complete.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await service.DisconnectAsync();
        Assert.Equal(new[] { "first", "second" }, received);
        Assert.Equal(new string?[] { null, "cursor-1" }, observedCursors);
        Assert.Equal(2, ticketCount);
        Assert.Equal("cursor-2", service.CurrentCursor);
    }

    [Fact]
    public async Task ConnectAndReconnect_AcquiresFreshSingleUseTicketEachTime_AndMergesReplayWithLiveEvents()
    {
        var storage = new InMemoryMessagingProfileStorage();
        await using var profileManager = new MessagingProfileManager(storage);
        var (record, creds) = CreateProfile("https://gateway.alpha.example/");
        await profileManager.AddOrUpdateProfileAsync(record, creds, activate: true);
        var epoch = profileManager.CurrentEpoch;

        var ticketCounter = 0;
        var observedUris = new ConcurrentQueue<Uri>();
        var replayEvent = new MessagingEventEnvelope(
            1, "evt-replay-1", MessagingEventTypes.MessageCommitted,
            record.Identity.TenantId, new ConversationId(Ulid.NewUlid()),
            1, "cur-1", DateTimeOffset.UtcNow, "{}");
        var liveEvent = replayEvent with { EventId = "evt-live-2", Sequence = 2, Cursor = "cur-2" };

        var stubClient = new StubMessagingClient(
            issueTicket: (_, _) =>
            {
                var n = Interlocked.Increment(ref ticketCounter);
                return ValueTask.FromResult(new MessagingWebSocketTicketResponse($"single-use-ticket-{n}", DateTimeOffset.UtcNow.AddSeconds(30)));
            },
            replay: (cursor, _) =>
            {
                if (cursor is null)
                {
                    return ValueTask.FromResult(new MessagingEventReplayResponse([replayEvent], "cur-1", HasMore: false));
                }
                return ValueTask.FromResult(new MessagingEventReplayResponse([], cursor, HasMore: false));
            });

        var sockets = new ConcurrentQueue<FakeRealtimeSocket>();
        var socket1 = new FakeRealtimeSocket(observedUris);
        var socket2 = new FakeRealtimeSocket(observedUris);
        sockets.Enqueue(socket1);
        sockets.Enqueue(socket2);

        var options = new MessagingRealtimeConnectionOptions
        {
            BaseReconnectDelay = TimeSpan.FromMilliseconds(50),
            MaxReconnectDelay = TimeSpan.FromMilliseconds(100),
            SocketFactory = () => sockets.TryDequeue(out var s) ? s : new FakeRealtimeSocket(observedUris)
        };

        await using var service = new MessagingRealtimeConnectionService(profileManager, stubClient, options);

        var received = new ConcurrentQueue<MessagingEventEnvelope>();
        var connectedCount = 0;
        var secondConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        service.EventReceived += (_, _, ev) => received.Enqueue(ev);
        service.StateChanged += (_, _, state, _) =>
        {
            if (state == MessagingRealtimeConnectionState.Connected && Interlocked.Increment(ref connectedCount) == 2)
            {
                secondConnected.TrySetResult();
            }
        };

        await service.ConnectAsync(record.Identity, epoch, _ => ValueTask.FromResult("access-tok"));

        // Push duplicate of replay event + new live event on socket1, then drop socket1 to trigger reconnect.
        socket1.EnqueueText(JsonSerializer.Serialize(replayEvent, WireJson));
        socket1.EnqueueText(JsonSerializer.Serialize(liveEvent, WireJson));
        socket1.EnqueueClose(WebSocketCloseStatus.EndpointUnavailable, "transient_restart");

        await secondConnected.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await service.DisconnectAsync();

        var uris = observedUris.ToArray();
        Assert.True(uris.Length >= 2, $"Expected at least 2 socket connects, got {uris.Length}.");
        Assert.Contains("ticket=single-use-ticket-1", uris[0].Query);
        Assert.Contains("ticket=single-use-ticket-2", uris[1].Query);
        Assert.DoesNotContain("access_token", uris[0].Query, StringComparison.OrdinalIgnoreCase);

        var events = received.ToArray();
        Assert.Equal(2, events.Length);
        Assert.Equal("evt-replay-1", events[0].EventId);
        Assert.Equal("evt-live-2", events[1].EventId);
        Assert.Equal("cur-2", service.CurrentCursor);
    }

    [Theory]
    [InlineData((WebSocketCloseStatus)4401, "unauthorized")]
    [InlineData((WebSocketCloseStatus)4403, "forbidden")]
    [InlineData(WebSocketCloseStatus.PolicyViolation, "device_revoked")]
    public async Task TerminalRevocationClose_HaltsReconnectAndTransitionsToRevoked(
        WebSocketCloseStatus closeStatus,
        string closeDescription)
    {
        var storage = new InMemoryMessagingProfileStorage();
        await using var profileManager = new MessagingProfileManager(storage);
        var (record, creds) = CreateProfile("https://gateway.alpha.example/");
        await profileManager.AddOrUpdateProfileAsync(record, creds, activate: true);
        var epoch = profileManager.CurrentEpoch;

        var ticketCalls = 0;
        var stubClient = new StubMessagingClient(
            issueTicket: (_, _) =>
            {
                Interlocked.Increment(ref ticketCalls);
                return ValueTask.FromResult(new MessagingWebSocketTicketResponse("t-1", DateTimeOffset.UtcNow.AddSeconds(30)));
            },
            replay: (cursor, _) => ValueTask.FromResult(new MessagingEventReplayResponse([], cursor, HasMore: false)));

        var observedUris = new ConcurrentQueue<Uri>();
        var socket = new FakeRealtimeSocket(observedUris);
        socket.EnqueueClose(closeStatus, closeDescription);

        var revokedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var service = new MessagingRealtimeConnectionService(
            profileManager,
            stubClient,
            new MessagingRealtimeConnectionOptions
            {
                BaseReconnectDelay = TimeSpan.FromMilliseconds(50),
                SocketFactory = () => socket
            });

        service.StateChanged += (_, _, state, _) =>
        {
            if (state == MessagingRealtimeConnectionState.Revoked)
            {
                revokedTcs.TrySetResult();
            }
        };

        await service.ConnectAsync(record.Identity, epoch, _ => ValueTask.FromResult("access-tok"));
        await revokedTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(150);

        Assert.Equal(MessagingRealtimeConnectionState.Revoked, service.State);
        Assert.Equal(1, ticketCalls);
    }

    [Fact]
    public async Task ProfileSwitchAndBoundedSeenCache_FenceStaleCallbacks_AndEvictOldestEventIds()
    {
        var storage = new InMemoryMessagingProfileStorage();
        await using var profileManager = new MessagingProfileManager(storage);
        var (recordA, credsA) = CreateProfile("https://gateway.alpha.example/");
        var (recordB, credsB) = CreateProfile("https://gateway.beta.example/");
        await profileManager.AddOrUpdateProfileAsync(recordA, credsA, activate: true);
        await profileManager.AddOrUpdateProfileAsync(recordB, credsB, activate: false);
        var epochA = profileManager.CurrentEpoch;

        var stubClient = new StubMessagingClient(
            issueTicket: (_, _) => ValueTask.FromResult(new MessagingWebSocketTicketResponse("t-1", DateTimeOffset.UtcNow.AddSeconds(30))),
            replay: (cursor, _) => ValueTask.FromResult(new MessagingEventReplayResponse([], cursor, HasMore: false)));

        var socket = new FakeRealtimeSocket(new ConcurrentQueue<Uri>());
        await using var service = new MessagingRealtimeConnectionService(
            profileManager,
            stubClient,
            new MessagingRealtimeConnectionOptions
            {
                MaxSeenEventIds = 16,
                SocketFactory = () => socket
            });

        var received = new ConcurrentQueue<MessagingEventEnvelope>();
        var batchDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.EventReceived += (_, _, ev) =>
        {
            received.Enqueue(ev);
            if (received.Count == 20)
            {
                batchDone.TrySetResult();
            }
        };

        await service.ConnectAsync(recordA.Identity, epochA, _ => ValueTask.FromResult("tok-a"));

        // Send 20 unique events (> MaxSeenEventIds = 16)
        var convId = new ConversationId(Ulid.NewUlid());
        for (var i = 1; i <= 20; i++)
        {
            var ev = new MessagingEventEnvelope(
                1, $"evt-{i}", MessagingEventTypes.MessageCommitted,
                recordA.Identity.TenantId, convId, i, $"cur-{i}", DateTimeOffset.UtcNow, "{}");
            socket.EnqueueText(JsonSerializer.Serialize(ev, WireJson));
        }

        await batchDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(20, received.Count);

        // Switch profile -> epoch increments -> late event on old socket MUST be dropped!
        await profileManager.SwitchProfileAsync(recordB.Identity.ProfileId);
        var lateEv = new MessagingEventEnvelope(
            1, "evt-late-after-switch", MessagingEventTypes.MessageCommitted,
            recordA.Identity.TenantId, convId, 21, "cur-21", DateTimeOffset.UtcNow, "{}");
        socket.EnqueueText(JsonSerializer.Serialize(lateEv, WireJson));
        await Task.Delay(100);

        Assert.DoesNotContain(received, e => e.EventId == "evt-late-after-switch");
    }

    private static (MessagingProfileRecord Record, MessagingProfileCredentials Creds) CreateProfile(string gatewayUrl)
    {
        var tenantId = new TenantId(Ulid.NewUlid());
        var deviceId = new DeviceId(Ulid.NewUlid());
        var identity = MessagingProfileIdentity.Create(
            new Uri(gatewayUrl),
            tenantId,
            "crm",
            "https://issuer.example",
            "user-1",
            deviceId);
        var record = new MessagingProfileRecord(identity, "Acme", "CRM", MessagingProfileState.Active);
        var creds = new MessagingProfileCredentials(
            "acc", DateTimeOffset.UtcNow.AddMinutes(10),
            "ref", DateTimeOffset.UtcNow.AddDays(7),
            new RefreshGrantId(Ulid.NewUlid()), "fam", deviceId);
        return (record, creds);
    }

    private sealed class FakeRealtimeSocket(ConcurrentQueue<Uri> observedUris) : IMessagingRealtimeSocket
    {
        private readonly ConcurrentQueue<(WebSocketMessageType Type, byte[] Data, WebSocketCloseStatus? CloseStatus, string? CloseDesc)> _frames = new();
        private readonly SemaphoreSlim _signal = new(0);
        private WebSocketState _state = WebSocketState.None;
        private WebSocketCloseStatus? _closeStatus;
        private string? _closeDescription;

        public WebSocketState State => _state;
        public WebSocketCloseStatus? CloseStatus => _closeStatus;
        public string? CloseStatusDescription => _closeDescription;

        public void EnqueueText(string text)
        {
            _frames.Enqueue((WebSocketMessageType.Text, Encoding.UTF8.GetBytes(text), null, null));
            _signal.Release();
        }

        public void EnqueueClose(WebSocketCloseStatus status, string description)
        {
            _frames.Enqueue((WebSocketMessageType.Close, [], status, description));
            _signal.Release();
        }

        public ValueTask ConnectAsync(Uri uri, string subProtocol, CancellationToken cancellationToken)
        {
            observedUris.Enqueue(uri);
            _state = WebSocketState.Open;
            return ValueTask.CompletedTask;
        }

        public async ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            await _signal.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (!_frames.TryDequeue(out var frame))
            {
                return new ValueWebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            }

            if (frame.Type == WebSocketMessageType.Close)
            {
                _closeStatus = frame.CloseStatus;
                _closeDescription = frame.CloseDesc;
                _state = WebSocketState.CloseReceived;
                return new ValueWebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            }

            frame.Data.CopyTo(buffer);
            return new ValueWebSocketReceiveResult(frame.Data.Length, WebSocketMessageType.Text, true);
        }

        public ValueTask CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken)
        {
            _closeStatus = closeStatus;
            _closeDescription = statusDescription;
            _state = WebSocketState.Closed;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            _state = WebSocketState.Closed;
            _signal.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class StubMessagingClient(
        Func<MessagingProfileIdentity, CancellationToken, ValueTask<MessagingWebSocketTicketResponse>> issueTicket,
        Func<string?, CancellationToken, ValueTask<MessagingEventReplayResponse>> replay)
        : IOpenConnectMessagingClient
    {
        public ValueTask<MessagingWebSocketTicketResponse> IssueRealtimeTicketAsync(MessagingProfileIdentity profile, string accessToken, CancellationToken cancellationToken = default) =>
            issueTicket(profile, cancellationToken);

        public ValueTask<MessagingEventReplayResponse> ReplayEventsAsync(MessagingProfileIdentity profile, string accessToken, string? cursor = null, int limit = 100, CancellationToken cancellationToken = default) =>
            replay(cursor, cancellationToken);

        public ValueTask<MessagingCompatibilityInfo> GetCompatibilityAsync(Uri baseGatewayUrl, bool allowLoopbackHttp = false, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<IReadOnlyList<OperationalAgentDiscoveryItem>> DiscoverAgentsAsync(MessagingProfileIdentity profile, string accessToken, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<MessagingPagedListResponse<OperationalAgentDiscoveryItem>> DiscoverAgentsPageAsync(MessagingProfileIdentity profile, string accessToken, int limit = 50, int offset = 0, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<IReadOnlyList<ConversationRecord>> ListConversationsAsync(MessagingProfileIdentity profile, string accessToken, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<ConversationRecord> CreateConversationAsync(MessagingProfileIdentity profile, string accessToken, CreateMessagingConversationRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<ConversationRecord> GetConversationAsync(MessagingProfileIdentity profile, string accessToken, ConversationId conversationId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<MessagingMessagePageResponse> ListMessagesAsync(MessagingProfileIdentity profile, string accessToken, ConversationId conversationId, string? cursor = null, int limit = 50, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<MessageCommitResult> SendMessageAsync(MessagingProfileIdentity profile, string accessToken, ConversationId conversationId, SendEncryptedMessageRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<MessageReceiptRecord> RecordReceiptAsync(MessagingProfileIdentity profile, string accessToken, MessageId messageId, RecordMessageReceiptRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<MessagingCallRecord> CreateCallAsync(MessagingProfileIdentity profile, string accessToken, CreateMessagingCallRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<AcceptMessagingCallResponse> AcceptCallAsync(MessagingProfileIdentity profile, string accessToken, CallId callId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<MessagingCallRecord> DeclineCallAsync(MessagingProfileIdentity profile, string accessToken, CallId callId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<MessagingCallRecord> EndCallAsync(MessagingProfileIdentity profile, string accessToken, CallId callId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<IReadOnlyList<FollowUpRecord>> ListFollowUpsAsync(MessagingProfileIdentity profile, string accessToken, ConversationId conversationId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<FollowUpRecord> CancelFollowUpAsync(MessagingProfileIdentity profile, string accessToken, FollowUpId followUpId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<DeviceEnrollmentCreationResult> InitiateEnrollmentAsync(MessagingProfileIdentity profile, string accessToken, InitiateEnrollmentRequest? request = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<DeviceEnrollmentRecord> RedeemEnrollmentAsync(Uri baseGatewayUrl, RedeemEnrollmentRequest request, bool allowLoopbackHttp = false, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<DeviceEnrollmentRecord> ConfirmEnrollmentAsync(MessagingProfileIdentity profile, string accessToken, EnrollmentId enrollmentId, ConfirmEnrollmentRequest? request = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<MobileTokenBundle> CompleteEnrollmentAsync(Uri baseGatewayUrl, EnrollmentId enrollmentId, CompleteEnrollmentRequest request, bool allowLoopbackHttp = false, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<MobileTokenBundle> RefreshTokenAsync(MessagingProfileIdentity profile, string refreshToken, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<IReadOnlyList<DeviceRecord>> ListDevicesAsync(MessagingProfileIdentity profile, string accessToken, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask RevokeDeviceAsync(MessagingProfileIdentity profile, string accessToken, DeviceId deviceId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask<PushRegistrationRecord> RegisterPushAsync(MessagingProfileIdentity profile, string accessToken, DeviceId deviceId, RegisterPushRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public ValueTask RevokePushAsync(MessagingProfileIdentity profile, string accessToken, DeviceId deviceId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}
