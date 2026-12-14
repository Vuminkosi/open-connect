using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Client.Messaging;
using OpenConnect.Core.Messaging;
using OpenConnect.Hosting.AspNetCore;
using OpenConnect.Hosting.AspNetCore.Messaging;
using Xunit;

namespace OpenConnect.Hosting.AspNetCore.Tests;

public sealed class MessagingSdkHostRoundTripTests
{
    private const string FixtureScheme = "Bearer";
    private const string AppId = "insurance-crm";

    [Fact]
    public async Task AttachmentEndpointsBoundKnownAndChunkedRequestBodies()
    {
        await using var host = await MessagingHostFixture.StartAsync(maxRequestBodyBytes: 128, maxAttachmentBytes: 16);
        using var http = host.CreateAuthenticatedHttpClient(new TenantId(Ulid.NewUlid()), new PrincipalId(Ulid.NewUlid()), null);
        using var known = new StringContent("{}" + new string(' ', 200), Encoding.UTF8, "application/json");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await http.PostAsync("openconnect/v1/messaging/attachments/init", known)).StatusCode);
        using var chunkedInit = new StreamingJsonContent("{}" + new string(' ', 200));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await http.PostAsync("openconnect/v1/messaging/attachments/init", chunkedInit)).StatusCode);
        using var chunkedComplete = new StreamingJsonContent("{}" + new string(' ', 5000));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await http.PostAsync("openconnect/v1/messaging/attachments/complete", chunkedComplete)).StatusCode);
        var tooLarge = new CompleteAttachmentRequest(new AttachmentId(Ulid.NewUlid()), Convert.ToBase64String(new byte[17]));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge,
            (await http.PostAsJsonAsync("openconnect/v1/messaging/attachments/complete", tooLarge, WireJson)).StatusCode);
        Assert.Equal(0, host.AttachmentStore.Count);
    }

    [Fact]
    public async Task CompletionCanReadConfiguredAttachmentWhenServerDefaultIsSmaller()
    {
        await using var host = await MessagingHostFixture.StartAsync(maxAttachmentBytes: 4096, maxServerBodyBytes: 1024);
        using var http = host.CreateAuthenticatedHttpClient(new TenantId(Ulid.NewUlid()), new PrincipalId(Ulid.NewUlid()), null);
        var payload = new CompleteAttachmentRequest(new AttachmentId(Ulid.NewUlid()), Convert.ToBase64String(new byte[2048]));
        var response = await http.PostAsJsonAsync("openconnect/v1/messaging/attachments/complete", payload, WireJson);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0, host.AttachmentStore.Count);
    }

    private sealed class StreamingJsonContent(string value) : HttpContent
    {
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(Encoding.UTF8.GetBytes(value)).AsTask();
    }
    private static readonly JsonSerializerOptions WireJson = OpenConnectMessagingJson.CreateOptions();

    [Fact]
    public async Task AuthenticatedApplicationScopesEnrollmentAcrossApplications()
    {
        await using var host = await MessagingHostFixture.StartAsync(useAuthenticatedApplicationId: true);
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        using var first = new HttpClient { BaseAddress = host.BaseAddress };
        using var second = new HttpClient { BaseAddress = host.BaseAddress };
        first.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", FormatToken(tenant, principal, device) + ":app-a");
        second.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", FormatToken(tenant, principal, device) + ":app-b");
        using var created = await first.PostAsJsonAsync("openconnect/v1/devices/enrollment", new InitiateEnrollmentRequest("https://gateway.company.example/"), WireJson);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var enrollment = await created.Content.ReadFromJsonAsync<DeviceEnrollmentCreationResult>(WireJson);
        Assert.NotNull(enrollment);
        Assert.Equal("app-a", enrollment.Record.ApplicationId);
        using var wrongApp = await second.PostAsJsonAsync($"openconnect/v1/devices/enrollment/{enrollment.Record.EnrollmentId.Value}/confirm", new ConfirmEnrollmentRequest(true), WireJson);
        Assert.Equal(HttpStatusCode.NotFound, wrongApp.StatusCode);
    }

    [Fact]
    public async Task RealtimeTicketUsesTheAuthenticatedApplication()
    {
        await using var host = await MessagingHostFixture.StartAsync(useAuthenticatedApplicationId: true);
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        await host.SeedVerifiedDeviceAsync(tenant, "app-a", principal, device, "device");
        using var client = new HttpClient { BaseAddress = host.BaseAddress };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", FormatToken(tenant, principal, device) + ":app-a");
        using var response = await client.PostAsync("openconnect/v1/messaging/realtime/ticket", null);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var ticket = await response.Content.ReadFromJsonAsync<MessagingWebSocketTicketResponse>(WireJson);
        Assert.NotNull(ticket);
        var uri = new UriBuilder(host.BaseAddress) { Scheme = "ws", Path = "/openconnect/v1/messaging/realtime", Query = "ticket=" + Uri.EscapeDataString(ticket!.Ticket) }.Uri;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var socket = new ClientWebSocket();
        socket.Options.AddSubProtocol(MessagingRealtimeWebSocketHandler.SubProtocol);
        await socket.ConnectAsync(uri, timeout.Token);
        Assert.Equal(WebSocketState.Open, socket.State);
        socket.Abort();
    }

    [Fact]
    public async Task SdkHostRoundTrip_CoversAllRepairedWireContracts()
    {
        await using var host = await MessagingHostFixture.StartAsync();

        var tenantA = new TenantId(Ulid.NewUlid());
        var alice = new PrincipalId(Ulid.NewUlid());
        var bob = new PrincipalId(Ulid.NewUlid());
        var agent = new AgentId("claims-triage-agent");
        var aliceDesktopDevice = new DeviceId(Ulid.NewUlid());
        var bobMobileDevice = new DeviceId(Ulid.NewUlid());

        host.SeedHuman(tenantA, AppId, alice);
        host.SeedHuman(tenantA, AppId, bob);
        host.SeedAgent(tenantA, AppId, agent, "Claims Triage", "Handles claims");
        await host.SeedVerifiedDeviceAsync(tenantA, AppId, alice, aliceDesktopDevice, "Alice Desktop");
        await host.SeedVerifiedDeviceAsync(tenantA, AppId, bob, bobMobileDevice, "Bob Phone");

        var storage = new InMemoryMessagingProfileStorage();
        await using var profileManager = new MessagingProfileManager(
            storage,
            handlerFactory: _ => new HttpClientHandler { AllowAutoRedirect = false });
        var sdk = new OpenConnectMessagingClient(
            profileManager,
            unauthenticatedHandlerFactory: _ => new HttpClientHandler { AllowAutoRedirect = false });

        // 1. Pre-enrollment compatibility probe (unauthenticated, aligned property names, no tenant/agent disclosure)
        var compat = await sdk.GetCompatibilityAsync(host.BaseAddress, allowLoopbackHttp: true);
        Assert.Equal("openconnect.messaging.v1", compat.ContractVersion);
        Assert.Equal("Acme Insurance", compat.CompanyDisplayName);
        Assert.Equal("Claims Workspace", compat.ApplicationDisplayName);
        Assert.Equal(AppId, compat.ApplicationId);
        Assert.Contains(MessagingCapabilityIds.InAppSend, compat.Capabilities);
        Assert.Contains(ConversationSecurityProfile.AgentE2EE, compat.SupportedSecurityProfiles);

        // Verify raw compatibility JSON does not leak tenantId or agents
        using (var rawClient = new HttpClient { BaseAddress = host.BaseAddress })
        {
            var rawCompat = await rawClient.GetStringAsync("openconnect/v1/messaging/compatibility");
            Assert.DoesNotContain("tenantId", rawCompat, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("claims-triage-agent", rawCompat, StringComparison.OrdinalIgnoreCase);
        }

        var aliceProfile = MessagingProfileIdentity.Create(
            host.BaseAddress, tenantA, AppId, "https://auth.company.example", alice.Value.ToString(), aliceDesktopDevice, allowLoopbackHttp: true);
        var bobProfile = MessagingProfileIdentity.Create(
            host.BaseAddress, tenantA, AppId, "https://auth.company.example", bob.Value.ToString(), bobMobileDevice, allowLoopbackHttp: true);

        var aliceToken = FormatToken(tenantA, alice, aliceDesktopDevice);
        var bobToken = FormatToken(tenantA, bob, bobMobileDevice);

        // 2. Discover agents (paged envelope)
        var discoveredAgents = await sdk.DiscoverAgentsAsync(aliceProfile, aliceToken);
        var agentItem = Assert.Single(discoveredAgents);
        Assert.Equal(agent, agentItem.AgentId);

        var discoveredPage = await sdk.DiscoverAgentsPageAsync(aliceProfile, aliceToken, limit: 10, offset: 0);
        Assert.Equal(1, discoveredPage.Total);
        Assert.Equal(10, discoveredPage.Limit);
        Assert.Equal(0, discoveredPage.Offset);

        // 3. Create conversation with InitialParticipants (verifies peers are NOT dropped!)
        var createdConv = await sdk.CreateConversationAsync(
            aliceProfile,
            aliceToken,
            new CreateMessagingConversationRequest(
                ConversationSecurityProfile.AgentE2EE,
                [
                    new MessagingActor(tenantA, AppId, ParticipantKind.Human, PrincipalId: bob),
                    new MessagingActor(tenantA, AppId, ParticipantKind.Agent, AgentId: agent)
                ]));

        Assert.Equal(ConversationSecurityProfile.AgentE2EE, createdConv.SecurityProfile);
        Assert.Contains(createdConv.Participants, p => p.Kind == ParticipantKind.Human && p.PrincipalId == alice);
        Assert.Contains(createdConv.Participants, p => p.Kind == ParticipantKind.Human && p.PrincipalId == bob);
        Assert.Contains(createdConv.Participants, p => p.Kind == ParticipantKind.Agent && p.AgentId == agent);

        // 4. List & Get conversations (wrapped { items })
        var convList = await sdk.ListConversationsAsync(aliceProfile, aliceToken);
        Assert.Contains(convList, c => c.ConversationId == createdConv.ConversationId);

        var fetchedConv = await sdk.GetConversationAsync(aliceProfile, aliceToken, createdConv.ConversationId);
        Assert.Equal(createdConv.ConversationId, fetchedConv.ConversationId);

        // 5. Send message, List messages ({ items, nextCursor, hasMore }), and Record receipt (with ConversationId)
        var envelope = new EncryptedMessageEnvelope(
            MessagingCryptoEnvelopeService.CanonicalProtocolName,
            CryptoEpoch: 1,
            CiphertextBase64: Convert.ToBase64String(Encoding.UTF8.GetBytes("ciphertext-1")),
            NonceBase64: Convert.ToBase64String(new byte[12]),
            AuthTagBase64: Convert.ToBase64String(new byte[16]));

        var committed = await sdk.SendMessageAsync(
            aliceProfile,
            aliceToken,
            createdConv.ConversationId,
            new SendEncryptedMessageRequest(envelope, "op-roundtrip-1", "corr-1"));
        Assert.False(committed.WasDeduplicated);
        Assert.Equal(1, committed.Message.Sequence);

        var msgPage = await sdk.ListMessagesAsync(aliceProfile, aliceToken, createdConv.ConversationId, limit: 10);
        var listedMsg = Assert.Single(msgPage.Items);
        Assert.Equal(committed.Message.MessageId, listedMsg.MessageId);
        Assert.NotNull(msgPage.NextCursor);
        Assert.False(msgPage.HasMore);

        var receipt = await sdk.RecordReceiptAsync(
            bobProfile,
            bobToken,
            committed.Message.MessageId,
            new RecordMessageReceiptRequest(createdConv.ConversationId, MessageReceiptKind.Delivered));
        Assert.Equal(createdConv.ConversationId, receipt.ConversationId);
        Assert.Equal(MessageReceiptKind.Delivered, receipt.Kind);
        Assert.Equal(bob, receipt.PrincipalId);

        // 6. Create call -> Accept call ({ call, voiceSessionId, admissionToken, admissionExpiresAt }) -> End call
        var call = await sdk.CreateCallAsync(
            aliceProfile,
            aliceToken,
            new CreateMessagingCallRequest(createdConv.ConversationId, CallMediaSecurityMode.EndpointE2EE, RequireEncryption: true));
        Assert.Equal(CallState.Invited, call.State);

        var accepted = await sdk.AcceptCallAsync(bobProfile, bobToken, call.CallId);
        Assert.Equal(CallState.Accepted, accepted.Call.State);
        Assert.Equal(bob, accepted.Call.AcceptedPrincipalId);
        Assert.NotEqual(default, accepted.VoiceSessionId.Value);
        Assert.False(string.IsNullOrWhiteSpace(accepted.AdmissionToken));
        Assert.True(accepted.AdmissionExpiresAt > DateTimeOffset.UtcNow);

        var ended = await sdk.EndCallAsync(bobProfile, bobToken, call.CallId);
        Assert.Equal(CallState.Ended, ended.State);

        // 7. Follow-ups: schedule -> ListFollowUpsAsync(conversationId) -> CancelFollowUpAsync
        var scheduledFu = await host.FollowUpCoordinator.ScheduleFollowUpAsync(
            new MessagingActor(tenantA, AppId, ParticipantKind.Agent, AgentId: agent),
            createdConv.ConversationId,
            bob,
            DateTimeOffset.UtcNow.AddMinutes(10),
            maxAttempts: 2,
            idempotencyKey: "fu-rt-1",
            causalEventId: "evt-rt-1");

        var followUps = await sdk.ListFollowUpsAsync(bobProfile, bobToken, createdConv.ConversationId);
        var listedFu = Assert.Single(followUps);
        Assert.Equal(scheduledFu.FollowUpId, listedFu.FollowUpId);

        var cancelledFu = await sdk.CancelFollowUpAsync(bobProfile, bobToken, scheduledFu.FollowUpId);
        Assert.Equal(FollowUpState.Cancelled, cancelledFu.State);

        // 8. Device enrollment lifecycle: Initiate -> Redeem -> Confirm -> Complete -> Refresh -> ListDevices -> Push -> Revoke
        var initiated = await sdk.InitiateEnrollmentAsync(
            aliceProfile,
            aliceToken,
            new InitiateEnrollmentRequest(BaseGatewayUrl: "https://gateway.company.example/"));
        Assert.Equal(EnrollmentState.Pending, initiated.Record.State);
        Assert.False(string.IsNullOrWhiteSpace(initiated.PlaintextEnrollmentToken));
        Assert.Equal(initiated.Record.EnrollmentId.Value.ToString(), initiated.QrPayload.PairingId);

        using var mobileKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var mobilePubKeyBase64 = Convert.ToBase64String(mobileKey.ExportSubjectPublicKeyInfo());
        var newMobileDeviceId = new DeviceId(Ulid.NewUlid());
        var claimChallenge = DeviceEnrollmentCoordinator.BuildClaimChallengeBytes(
            initiated.Record.EnrollmentId,
            initiated.Record.TokenHashSha256,
            newMobileDeviceId);
        var claimSig = mobileKey.SignData(claimChallenge, HashAlgorithmName.SHA256);

        var claimed = await sdk.RedeemEnrollmentAsync(
            host.BaseAddress,
            new RedeemEnrollmentRequest(
                initiated.PlaintextEnrollmentToken,
                newMobileDeviceId,
                mobilePubKeyBase64,
                "Alice Android",
                DevicePlatform.Android,
                Convert.ToBase64String(claimSig)),
            allowLoopbackHttp: true);
        Assert.Equal(EnrollmentState.Claimed, claimed.State);
        Assert.False(string.IsNullOrWhiteSpace(claimed.ChallengeNonceBase64));

        var confirmed = await sdk.ConfirmEnrollmentAsync(aliceProfile, aliceToken, initiated.Record.EnrollmentId);
        Assert.Equal(EnrollmentState.Approved, confirmed.State);

        var completionChallenge = Convert.FromBase64String(claimed.ChallengeNonceBase64!);
        var completionSig = mobileKey.SignData(completionChallenge, HashAlgorithmName.SHA256);

        using (var unauthenticated = new HttpClient { BaseAddress = host.BaseAddress })
        using (var wrongAudience = await unauthenticated.PostAsJsonAsync(
            $"openconnect/v1/devices/enrollment/{initiated.Record.EnrollmentId.Value}/complete",
            new CompleteEnrollmentRequest(tenantA, newMobileDeviceId, Convert.ToBase64String(completionSig), "other-audience"), WireJson))
            Assert.Equal(HttpStatusCode.BadRequest, wrongAudience.StatusCode);

        var tokenBundle = await sdk.CompleteEnrollmentAsync(
            host.BaseAddress,
            initiated.Record.EnrollmentId,
            new CompleteEnrollmentRequest(
                tenantA,
                newMobileDeviceId,
                Convert.ToBase64String(completionSig),
                "openconnect-messaging"),
            allowLoopbackHttp: true);
        Assert.False(string.IsNullOrWhiteSpace(tokenBundle.AccessToken));
        Assert.False(string.IsNullOrWhiteSpace(tokenBundle.RefreshToken));
        Assert.Equal(newMobileDeviceId, tokenBundle.DeviceId);

        var aliceMobileProfile = MessagingProfileIdentity.Create(
            host.BaseAddress, tenantA, AppId, "https://auth.company.example", alice.Value.ToString(), newMobileDeviceId, allowLoopbackHttp: true);
        var rotatedBundle = await sdk.RefreshTokenAsync(aliceMobileProfile, tokenBundle.RefreshToken);
        Assert.NotEqual(tokenBundle.RefreshToken, rotatedBundle.RefreshToken);

        // 9. List devices ({ items }) + RegisterPush (ProtectedTokenHandle) + RevokePush + RevokeDevice
        var devices = await sdk.ListDevicesAsync(aliceProfile, aliceToken);
        Assert.Contains(devices, d => d.DeviceId == newMobileDeviceId && d.Status == DeviceStatus.Verified);

        var aliceMobileToken = FormatToken(tenantA, alice, newMobileDeviceId);
        var pushReg = await sdk.RegisterPushAsync(
            aliceMobileProfile,
            aliceMobileToken,
            newMobileDeviceId,
            new RegisterPushRequest(PushProviderKind.Fcm, "protected-fcm-handle-v1", ConsentGranted: true));
        Assert.Equal("protected-fcm-handle-v1", pushReg.ProtectedTokenHandle);
        Assert.Equal(PushRegistrationStatus.Active, pushReg.Status);

        await sdk.RevokePushAsync(aliceMobileProfile, aliceMobileToken, newMobileDeviceId);
        await sdk.RevokeDeviceAsync(aliceProfile, aliceToken, newMobileDeviceId);

        var devicesAfterRevoke = await sdk.ListDevicesAsync(aliceProfile, aliceToken);
        Assert.Contains(devicesAfterRevoke, d => d.DeviceId == newMobileDeviceId && d.Status == DeviceStatus.Revoked);

        // 10. Event replay
        var replay = await sdk.ReplayEventsAsync(aliceProfile, aliceToken);
        Assert.NotNull(replay.Events);
    }

    [Fact]
    public async Task Replay_page_size_one_keeps_equal_sequences_from_distinct_conversations()
    {
        await using var host = await MessagingHostFixture.StartAsync();
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        await host.SeedVerifiedDeviceAsync(tenant, AppId, principal, device, "device");
        var store = (InMemoryConversationAndReplayStore)host.ReplayStore;
        store.Events.Add(new MessagingEventEnvelope(1, "event-a", "messaging.message.committed", tenant, new ConversationId(Ulid.NewUlid()), 1, "", DateTimeOffset.UtcNow, "{}"));
        store.Events.Add(new MessagingEventEnvelope(1, "event-b", "messaging.message.committed", tenant, new ConversationId(Ulid.NewUlid()), 1, "", DateTimeOffset.UtcNow, "{}"));
        using var client = new HttpClient { BaseAddress = host.BaseAddress };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", FormatToken(tenant, principal, device));
        var first = await client.GetFromJsonAsync<MessagingEventReplayResponse>("openconnect/v1/messaging/events?limit=1", WireJson);
        Assert.Equal("event-a", Assert.Single(first!.Events).EventId);
        var second = await client.GetFromJsonAsync<MessagingEventReplayResponse>("openconnect/v1/messaging/events?limit=1&cursor=" + Uri.EscapeDataString(first.NextCursor!), WireJson);
        Assert.Equal("event-b", Assert.Single(second!.Events).EventId);
        var third = await client.GetFromJsonAsync<MessagingEventReplayResponse>("openconnect/v1/messaging/events?limit=1&cursor=" + Uri.EscapeDataString(second.NextCursor!), WireJson);
        Assert.Empty(third!.Events);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", FormatToken(new TenantId(Ulid.NewUlid()), principal, device));
        var forbidden = await client.GetAsync("openconnect/v1/messaging/events?limit=1&cursor=" + Uri.EscapeDataString(first.NextCursor!));
        Assert.NotEqual(HttpStatusCode.OK, forbidden.StatusCode);
        await host.SeedVerifiedDeviceAsync(tenant, AppId, principal, device, "device", revoked: true);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", FormatToken(tenant, principal, device));
        var revoked = await client.GetAsync("openconnect/v1/messaging/events?limit=1&cursor=" + Uri.EscapeDataString(first.NextCursor!));
        Assert.Equal(HttpStatusCode.Forbidden, revoked.StatusCode);
    }

    [Fact]
    public async Task Realtime_ticket_requires_matching_application_and_current_verified_device()
    {
        await using var host = await MessagingHostFixture.StartAsync();
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        await host.SeedVerifiedDeviceAsync(tenant, AppId, principal, device, "device");
        using var client = new HttpClient { BaseAddress = host.BaseAddress };
        var token = FormatToken(tenant, principal, device);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token + ":other-app");
        var wrongApplication = await client.PostAsync("openconnect/v1/messaging/realtime/ticket", null);
        Assert.Equal(HttpStatusCode.Forbidden, wrongApplication.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var valid = await client.PostAsync("openconnect/v1/messaging/realtime/ticket", null);
        Assert.Equal(HttpStatusCode.Created, valid.StatusCode);
        var ticket = await valid.Content.ReadFromJsonAsync<MessagingWebSocketTicketResponse>(WireJson);
        Assert.NotNull(ticket);
        var existing = await host.DeviceStore.GetDeviceAsync(tenant, device);
        await host.DeviceStore.UpsertDeviceAsync(existing! with { Status = DeviceStatus.PendingVerification });
        var pending = await client.PostAsync("openconnect/v1/messaging/realtime/ticket", null);
        Assert.Equal(HttpStatusCode.Forbidden, pending.StatusCode);
        await host.SeedVerifiedDeviceAsync(tenant, AppId, principal, device, "device", revoked: true);
        var revoked = await client.PostAsync("openconnect/v1/messaging/realtime/ticket", null);
        Assert.Equal(HttpStatusCode.Forbidden, revoked.StatusCode);
        var socketUri = new UriBuilder(host.BaseAddress) { Scheme = "ws", Path = "/openconnect/v1/messaging/realtime", Query = "ticket=" + Uri.EscapeDataString(ticket!.Ticket) }.Uri;
        using var socket = new ClientWebSocket();
        await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(socketUri, CancellationToken.None));
    }

    [Fact]
    public async Task Verified_device_receives_a_realtime_event_through_single_use_ticket()
    {
        await using var host = await MessagingHostFixture.StartAsync();
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        await host.SeedVerifiedDeviceAsync(tenant, AppId, principal, device, "device");
        using var client = new HttpClient { BaseAddress = host.BaseAddress };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", FormatToken(tenant, principal, device));
        var response = await client.PostAsync("openconnect/v1/messaging/realtime/ticket", null);
        var ticket = await response.Content.ReadFromJsonAsync<MessagingWebSocketTicketResponse>(WireJson);
        Assert.NotNull(ticket);
        var uri = new UriBuilder(host.BaseAddress) { Scheme = "ws", Path = "/openconnect/v1/messaging/realtime", Query = "ticket=" + Uri.EscapeDataString(ticket!.Ticket) }.Uri;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var socket = new ClientWebSocket();
        socket.Options.AddSubProtocol(MessagingRealtimeWebSocketHandler.SubProtocol);
        await socket.ConnectAsync(uri, timeout.Token);
        Assert.Equal(WebSocketState.Open, socket.State);
        while (host.RealtimeHub.ActiveConnectionCount == 0)
            await Task.Delay(10, timeout.Token);
        var envelope = new MessagingEventEnvelope(1, "event-live", MessagingEventTypes.MessageCommitted, tenant, new ConversationId(Ulid.NewUlid()), 1, "live", DateTimeOffset.UtcNow, "{}");
        await host.RealtimeHub.PublishToPrincipalAsync(tenant, principal, envelope);
        var buffer = new byte[8192];
        var received = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token);
        var decoded = JsonSerializer.Deserialize<MessagingEventEnvelope>(buffer.AsSpan(0, received.Count), WireJson);
        Assert.Equal("event-live", decoded?.EventId);
        using var replayedTicket = new ClientWebSocket();
        await Assert.ThrowsAsync<WebSocketException>(() => replayedTicket.ConnectAsync(uri, timeout.Token));
        socket.Abort();
    }

    [Fact]
    public async Task Realtime_connection_revalidates_device_revoked_outside_the_local_hub()
    {
        await using var host = await MessagingHostFixture.StartAsync(deviceValidationInterval: TimeSpan.FromMilliseconds(100));
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        await host.SeedVerifiedDeviceAsync(tenant, AppId, principal, device, "device");
        using var client = new HttpClient { BaseAddress = host.BaseAddress };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", FormatToken(tenant, principal, device));
        var response = await client.PostAsync("openconnect/v1/messaging/realtime/ticket", null);
        var ticket = await response.Content.ReadFromJsonAsync<MessagingWebSocketTicketResponse>(WireJson);
        var uri = new UriBuilder(host.BaseAddress) { Scheme = "ws", Path = "/openconnect/v1/messaging/realtime", Query = "ticket=" + Uri.EscapeDataString(ticket!.Ticket) }.Uri;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(uri, timeout.Token);
        while (host.RealtimeHub.ActiveConnectionCount == 0)
            await Task.Delay(10, timeout.Token);
        // Update the authoritative store directly, without invoking this process's hub revocation method.
        await host.SeedVerifiedDeviceAsync(tenant, AppId, principal, device, "device", revoked: true);
        var buffer = new byte[1024];
        var close = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), timeout.Token);
        Assert.Equal(WebSocketMessageType.Close, close.MessageType);
        Assert.Equal(4403, (int?)close.CloseStatus);
        Assert.Equal("device_revoked", close.CloseStatusDescription);
        socket.Abort();
    }

    [Fact]
    public async Task Realtime_event_is_not_sent_after_device_revocation()
    {
        await using var host = await MessagingHostFixture.StartAsync(deviceValidationInterval: TimeSpan.FromSeconds(30));
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        await host.SeedVerifiedDeviceAsync(tenant, AppId, principal, device, "device");
        using var client = new HttpClient { BaseAddress = host.BaseAddress };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", FormatToken(tenant, principal, device));
        var response = await client.PostAsync("openconnect/v1/messaging/realtime/ticket", null);
        var ticket = await response.Content.ReadFromJsonAsync<MessagingWebSocketTicketResponse>(WireJson);
        var uri = new UriBuilder(host.BaseAddress) { Scheme = "ws", Path = "/openconnect/v1/messaging/realtime", Query = "ticket=" + Uri.EscapeDataString(ticket!.Ticket) }.Uri;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(uri, timeout.Token);
        while (host.RealtimeHub.ActiveConnectionCount == 0)
            await Task.Delay(10, timeout.Token);
        await host.SeedVerifiedDeviceAsync(tenant, AppId, principal, device, "device", revoked: true);
        var envelope = new MessagingEventEnvelope(1, "after-revocation", MessagingEventTypes.MessageCommitted, tenant, new ConversationId(Ulid.NewUlid()), 1, "cursor", DateTimeOffset.UtcNow, "{}");
        await host.RealtimeHub.PublishToPrincipalAsync(tenant, principal, envelope);
        var close = await socket.ReceiveAsync(new ArraySegment<byte>(new byte[1024]), timeout.Token);
        Assert.Equal(WebSocketMessageType.Close, close.MessageType);
        Assert.Equal(4403, (int?)close.CloseStatus);
        socket.Abort();
    }

    [Fact]
    public async Task Realtime_connection_closes_retryably_when_device_store_is_unavailable()
    {
        await using var host = await MessagingHostFixture.StartAsync(deviceValidationInterval: TimeSpan.FromMilliseconds(100));
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        await host.SeedVerifiedDeviceAsync(tenant, AppId, principal, device, "device");
        using var client = new HttpClient { BaseAddress = host.BaseAddress };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", FormatToken(tenant, principal, device));
        var response = await client.PostAsync("openconnect/v1/messaging/realtime/ticket", null);
        var ticket = await response.Content.ReadFromJsonAsync<MessagingWebSocketTicketResponse>(WireJson);
        var uri = new UriBuilder(host.BaseAddress) { Scheme = "ws", Path = "/openconnect/v1/messaging/realtime", Query = "ticket=" + Uri.EscapeDataString(ticket!.Ticket) }.Uri;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(uri, timeout.Token);
        while (host.RealtimeHub.ActiveConnectionCount == 0)
            await Task.Delay(10, timeout.Token);
        host.DeviceStore.FailReads = true;
        var close = await socket.ReceiveAsync(new ArraySegment<byte>(new byte[1024]), timeout.Token);
        Assert.Equal(WebSocketMessageType.Close, close.MessageType);
        Assert.Equal(WebSocketCloseStatus.InternalServerError, close.CloseStatus);
        Assert.Equal("authorization_unavailable", close.CloseStatusDescription);
        socket.Abort();
    }

    [Fact]
    public async Task Realtime_connection_closes_when_device_store_ignores_cancellation()
    {
        await using var host = await MessagingHostFixture.StartAsync(deviceValidationInterval: TimeSpan.FromMilliseconds(100));
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        var record = await host.SeedVerifiedDeviceAsync(tenant, AppId, principal, device, "device");
        using var client = new HttpClient { BaseAddress = host.BaseAddress };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", FormatToken(tenant, principal, device));
        var response = await client.PostAsync("openconnect/v1/messaging/realtime/ticket", null);
        var ticket = await response.Content.ReadFromJsonAsync<MessagingWebSocketTicketResponse>(WireJson);
        var uri = new UriBuilder(host.BaseAddress) { Scheme = "ws", Path = "/openconnect/v1/messaging/realtime", Query = "ticket=" + Uri.EscapeDataString(ticket!.Ticket) }.Uri;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(uri, timeout.Token);
        while (host.RealtimeHub.ActiveConnectionCount == 0)
            await Task.Delay(10, timeout.Token);
        var stalled = new TaskCompletionSource<DeviceRecord?>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.DeviceStore.StalledRead = stalled;
        try
        {
            var close = await socket.ReceiveAsync(new ArraySegment<byte>(new byte[1024]), timeout.Token);
            Assert.Equal(WebSocketMessageType.Close, close.MessageType);
            Assert.Equal(WebSocketCloseStatus.InternalServerError, close.CloseStatus);
            Assert.Equal("authorization_unavailable", close.CloseStatusDescription);
        }
        finally
        {
            stalled.TrySetResult(record);
            socket.Abort();
        }
    }

    [Fact]
    public async Task Realtime_socket_closes_when_the_ticket_credential_expires()
    {
        await using var host = await MessagingHostFixture.StartAsync();
        var tenant = new TenantId(Ulid.NewUlid());
        var principal = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        await host.SeedVerifiedDeviceAsync(tenant, AppId, principal, device, "device");
        using var client = new HttpClient { BaseAddress = host.BaseAddress };
        var expiry = DateTimeOffset.UtcNow.AddSeconds(3).ToUnixTimeSeconds();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", FormatToken(tenant, principal, device) + $":{AppId}:{expiry}");
        var response = await client.PostAsync("openconnect/v1/messaging/realtime/ticket", null);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var ticket = await response.Content.ReadFromJsonAsync<MessagingWebSocketTicketResponse>(WireJson);
        var uri = new UriBuilder(host.BaseAddress) { Scheme = "ws", Path = "/openconnect/v1/messaging/realtime", Query = "ticket=" + Uri.EscapeDataString(ticket!.Ticket) }.Uri;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(uri, timeout.Token);
        var close = await socket.ReceiveAsync(new ArraySegment<byte>(new byte[1024]), timeout.Token);
        Assert.Equal(WebSocketMessageType.Close, close.MessageType);
        Assert.Equal(4401, (int?)close.CloseStatus);
        Assert.Equal("credential_expired", close.CloseStatusDescription);
        socket.Abort();
        var expiredRequest = await client.PostAsync("openconnect/v1/messaging/realtime/ticket", null);
        Assert.Equal(HttpStatusCode.Forbidden, expiredRequest.StatusCode);
    }

    [Fact]
    public async Task NegativeAuthorization_DeniesWrongActorCrossTenantForgedOrRevokedDevice_WithZeroStoreEffects()
    {
        await using var host = await MessagingHostFixture.StartAsync(maxKeyPackageConsumptionsPerMinute: 2);

        var tenantA = new TenantId(Ulid.NewUlid());
        var tenantB = new TenantId(Ulid.NewUlid());
        var alice = new PrincipalId(Ulid.NewUlid());
        var mallorySameTenant = new PrincipalId(Ulid.NewUlid());
        var eveCrossTenant = new PrincipalId(Ulid.NewUlid());
        var agent = new AgentId("ops-agent");

        var aliceDevice = new DeviceId(Ulid.NewUlid());
        var malloryDevice = new DeviceId(Ulid.NewUlid());
        var revokedDevice = new DeviceId(Ulid.NewUlid());
        var forgedDevice = new DeviceId(Ulid.NewUlid());

        host.SeedHuman(tenantA, AppId, alice);
        host.SeedHuman(tenantA, AppId, mallorySameTenant);
        host.SeedHuman(tenantB, AppId, eveCrossTenant);
        host.SeedAgent(tenantA, AppId, agent, "Ops Agent", "Ops");
        await host.SeedVerifiedDeviceAsync(tenantA, AppId, alice, aliceDevice, "Alice Device");
        await host.SeedVerifiedDeviceAsync(tenantA, AppId, mallorySameTenant, malloryDevice, "Mallory Device");
        await host.SeedVerifiedDeviceAsync(tenantA, AppId, alice, revokedDevice, "Revoked Device", revoked: true);

        var storage = new InMemoryMessagingProfileStorage();
        await using var profileManager = new MessagingProfileManager(
            storage,
            handlerFactory: _ => new HttpClientHandler { AllowAutoRedirect = false });
        var sdk = new OpenConnectMessagingClient(profileManager);

        var aliceProfile = MessagingProfileIdentity.Create(host.BaseAddress, tenantA, AppId, "https://auth.company.example", alice.Value.ToString(), aliceDevice, allowLoopbackHttp: true);
        var malloryProfile = MessagingProfileIdentity.Create(host.BaseAddress, tenantA, AppId, "https://auth.company.example", mallorySameTenant.Value.ToString(), malloryDevice, allowLoopbackHttp: true);
        var eveProfile = MessagingProfileIdentity.Create(host.BaseAddress, tenantB, AppId, "https://auth.company.example", eveCrossTenant.Value.ToString(), forgedDevice, allowLoopbackHttp: true);

        var aliceToken = FormatToken(tenantA, alice, aliceDevice);
        var malloryToken = FormatToken(tenantA, mallorySameTenant, malloryDevice);
        var eveToken = FormatToken(tenantB, eveCrossTenant, forgedDevice);

        var conv = await sdk.CreateConversationAsync(
            aliceProfile,
            aliceToken,
            new CreateMessagingConversationRequest(
                ConversationSecurityProfile.AgentE2EE,
                [new MessagingActor(tenantA, AppId, ParticipantKind.Agent, AgentId: agent)]));

        // --- M6.1: Follow-up cancellation by same-tenant other actor and cross-tenant actor ---
        var fu = await host.FollowUpCoordinator.ScheduleFollowUpAsync(
            new MessagingActor(tenantA, AppId, ParticipantKind.Agent, AgentId: agent),
            conv.ConversationId,
            alice,
            DateTimeOffset.UtcNow.AddMinutes(5),
            2,
            "fu-neg-1",
            "evt-neg-1");

        var malloryCancelEx = await Assert.ThrowsAsync<MessagingDomainException>(async () =>
            await sdk.CancelFollowUpAsync(malloryProfile, malloryToken, fu.FollowUpId));
        Assert.Equal(403, malloryCancelEx.StatusCode);
        Assert.Equal(FollowUpState.Scheduled, (await host.FollowUpStore.GetFollowUpAsync(tenantA, fu.FollowUpId))!.State);

        var eveCancelEx = await Assert.ThrowsAsync<MessagingDomainException>(async () =>
            await sdk.CancelFollowUpAsync(eveProfile, eveToken, fu.FollowUpId));
        Assert.Equal(404, eveCancelEx.StatusCode);
        Assert.Equal(FollowUpState.Scheduled, (await host.FollowUpStore.GetFollowUpAsync(tenantA, fu.FollowUpId))!.State);

        // --- M6.2: Attachment completion by same-tenant other actor ---
        var payloadBytes = Encoding.UTF8.GetBytes("encrypted-attachment-bytes");
        var digest = Convert.ToHexString(SHA256.HashData(payloadBytes)).ToLowerInvariant();

        using var aliceHttp = host.CreateAuthenticatedHttpClient(tenantA, alice, aliceDevice);
        using var malloryHttp = host.CreateAuthenticatedHttpClient(tenantA, mallorySameTenant, malloryDevice);

        var initResp = await aliceHttp.PostAsJsonAsync(
            "openconnect/v1/messaging/attachments/init",
            new InitAttachmentRequest(conv.ConversationId, payloadBytes.Length, digest),
            WireJson);
        Assert.Equal(HttpStatusCode.Created, initResp.StatusCode);
        var reserved = await initResp.Content.ReadFromJsonAsync<AttachmentRecord>(WireJson);
        Assert.NotNull(reserved);

        var malloryComplete = await malloryHttp.PostAsJsonAsync(
            "openconnect/v1/messaging/attachments/complete",
            new CompleteAttachmentRequest(reserved!.AttachmentId, Convert.ToBase64String(payloadBytes)),
            WireJson);
        Assert.Equal(HttpStatusCode.Forbidden, malloryComplete.StatusCode);
        Assert.Equal(AttachmentState.Reserved, host.AttachmentStore.GetState(reserved.AttachmentId));

        // --- M6.3: Key publication with forged/unowned/revoked device -> 403 and zero store mutation ---
        var forgedPubResp = await aliceHttp.PostAsJsonAsync(
            "openconnect/v1/messaging/keys/packages",
            new PublishKeyPackageRequest("mls.v1", Convert.ToBase64String([1, 2, 3]), DeviceId: forgedDevice),
            WireJson);
        Assert.Equal(HttpStatusCode.Forbidden, forgedPubResp.StatusCode);
        Assert.Equal(0, host.KeyPackageStore.Count);

        using var aliceNoDeviceClaimHttp = host.CreateAuthenticatedHttpClient(tenantA, alice, deviceId: null);
        var revokedPubResp = await aliceNoDeviceClaimHttp.PostAsJsonAsync(
            "openconnect/v1/messaging/keys/packages",
            new PublishKeyPackageRequest("mls.v1", Convert.ToBase64String([1, 2, 3]), DeviceId: revokedDevice),
            WireJson);
        Assert.Equal(HttpStatusCode.Forbidden, revokedPubResp.StatusCode);
        Assert.Equal(0, host.KeyPackageStore.Count);

        var stolenDevicePubResp = await aliceNoDeviceClaimHttp.PostAsJsonAsync(
            "openconnect/v1/messaging/keys/packages",
            new PublishKeyPackageRequest("mls.v1", Convert.ToBase64String([1, 2, 3]), DeviceId: malloryDevice),
            WireJson);
        Assert.Equal(HttpStatusCode.Forbidden, stolenDevicePubResp.StatusCode);
        Assert.Equal(0, host.KeyPackageStore.Count);

        // Valid device publishes 3 key packages
        for (var i = 0; i < 3; i++)
        {
            var validPubResp = await aliceHttp.PostAsJsonAsync(
                "openconnect/v1/messaging/keys/packages",
                new PublishKeyPackageRequest("mls.v1", Convert.ToBase64String([(byte)(i + 1)]), DeviceId: aliceDevice),
                WireJson);
            Assert.Equal(HttpStatusCode.Created, validPubResp.StatusCode);
        }
        Assert.Equal(3, host.KeyPackageStore.Count);

        // Unauthorized peer denied by authorizer -> 403 and zero packages consumed!
        host.Authorizer.DenyPrincipal = mallorySameTenant;
        var deniedConsume = await malloryHttp.GetAsync($"openconnect/v1/messaging/keys/packages?principalId={alice.Value}");
        Assert.Equal(HttpStatusCode.Forbidden, deniedConsume.StatusCode);
        Assert.Equal(3, host.KeyPackageStore.AvailableCount);

        // Authorized peer consumes up to rate limit (2/min), 3rd hits 429 rate_limited with 1 package still unconsumed!
        host.Authorizer.DenyPrincipal = null;
        var c1 = await malloryHttp.GetAsync($"openconnect/v1/messaging/keys/packages?principalId={alice.Value}");
        var c2 = await malloryHttp.GetAsync($"openconnect/v1/messaging/keys/packages?principalId={alice.Value}");
        var c3 = await malloryHttp.GetAsync($"openconnect/v1/messaging/keys/packages?principalId={alice.Value}");
        Assert.Equal(HttpStatusCode.OK, c1.StatusCode);
        Assert.Equal(HttpStatusCode.OK, c2.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, c3.StatusCode);
        Assert.Equal(1, host.KeyPackageStore.AvailableCount);

        // --- M6.4: Push registration for unowned/revoked device fails closed ---
        var forgedPushEx = await Assert.ThrowsAsync<MessagingDomainException>(async () =>
            await sdk.RegisterPushAsync(aliceProfile, aliceToken, forgedDevice, new RegisterPushRequest(PushProviderKind.Fcm, "h1", true)));
        Assert.Equal(403, forgedPushEx.StatusCode);
        Assert.Equal(0, host.PushStore.Count);
    }

    [Fact]
    public async Task ScheduleFollowUp_RequiresActiveParticipantAndAuthorizedAgent_WithZeroStoreEffects()
    {
        await using var host = await MessagingHostFixture.StartAsync();
        var tenantA = new TenantId(Ulid.NewUlid());
        var tenantB = new TenantId(Ulid.NewUlid());
        var alice = new PrincipalId(Ulid.NewUlid());
        var mallory = new PrincipalId(Ulid.NewUlid());
        var eve = new PrincipalId(Ulid.NewUlid());
        var agent = new AgentId("ops-agent");
        host.SeedHuman(tenantA, AppId, alice);
        host.SeedHuman(tenantA, AppId, mallory);
        host.SeedHuman(tenantB, AppId, eve);
        host.SeedAgent(tenantA, AppId, agent, "Ops Agent", "Ops");
        var aliceDevice = new DeviceId(Ulid.NewUlid());
        await host.SeedVerifiedDeviceAsync(tenantA, AppId, alice, aliceDevice, "Alice Device");

        var storage = new InMemoryMessagingProfileStorage();
        await using var profileManager = new MessagingProfileManager(
            storage,
            handlerFactory: _ => new HttpClientHandler { AllowAutoRedirect = false });
        var sdk = new OpenConnectMessagingClient(profileManager);
        var aliceProfile = MessagingProfileIdentity.Create(host.BaseAddress, tenantA, AppId, "https://auth.company.example", alice.Value.ToString(), aliceDevice, allowLoopbackHttp: true);
        var conv = await sdk.CreateConversationAsync(
            aliceProfile,
            FormatToken(tenantA, alice, aliceDevice),
            new CreateMessagingConversationRequest(
                ConversationSecurityProfile.AgentE2EE,
                [new MessagingActor(tenantA, AppId, ParticipantKind.Agent, AgentId: agent)]));

        HttpClient Client(TenantId t, PrincipalId p)
        {
            var c = new HttpClient { BaseAddress = host.BaseAddress };
            c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", FormatToken(t, p, null));
            return c;
        }

        ScheduleFollowUpRequest Body(string key) => new(
            conv.ConversationId, alice, agent, DateTimeOffset.UtcNow.AddMinutes(5), 2, key, "evt-" + key);

        const string Path = "openconnect/v1/messaging/followups";

        // (a) same-tenant non-participant: 404, nothing stored
        using (var malloryHttp = Client(tenantA, mallory))
        {
            var resp = await malloryHttp.PostAsJsonAsync(Path, Body("fu-a"), WireJson);
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }
        Assert.Equal(0, host.FollowUpStore.Count);

        // (d) cross-tenant caller: 404, nothing stored
        using (var eveHttp = Client(tenantB, eve))
        {
            var resp = await eveHttp.PostAsJsonAsync(Path, Body("fu-d"), WireJson);
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
        }
        Assert.Equal(0, host.FollowUpStore.Count);

        using var aliceHttp = Client(tenantA, alice);

        // (b) participant, authorizer denies the asserted agent: 403, nothing stored
        host.Authorizer.DenyFollowUpTargetAgent = agent;
        var denied = await aliceHttp.PostAsJsonAsync(Path, Body("fu-b"), WireJson);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(0, host.FollowUpStore.Count);
        Assert.NotNull(host.Authorizer.LastFollowUpTargetAgent);
        Assert.Equal(ParticipantKind.Agent, host.Authorizer.LastFollowUpTargetAgent!.Kind);
        Assert.Equal(agent, host.Authorizer.LastFollowUpTargetAgent.AgentId);
        Assert.Null(host.Authorizer.LastFollowUpTargetAgent.PrincipalId);
        Assert.Null(host.Authorizer.LastFollowUpTargetAgent.DeviceId);
        host.Authorizer.DenyFollowUpTargetAgent = null;

        // (c) participant with authorized agent: 201 and stored with the agent id
        var created = await aliceHttp.PostAsJsonAsync(Path, Body("fu-c"), WireJson);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var stored = Assert.Single(host.FollowUpStore.Items);
        Assert.Equal(agent, stored.AgentId);

        // (e) same-tenant non-owner cancel returns 403 and leaves the follow-up scheduled
        using (var malloryHttp = Client(tenantA, mallory))
        {
            var cancel = await malloryHttp.DeleteAsync($"{Path}/{stored.FollowUpId.Value}");
            Assert.Equal(HttpStatusCode.Forbidden, cancel.StatusCode);
        }
        Assert.Equal(FollowUpState.Scheduled, (await host.FollowUpStore.GetFollowUpAsync(tenantA, stored.FollowUpId))!.State);
    }

    [Fact]
    public async Task ScheduleFollowUp_FailsClosedWith503_WhenConversationStoreOrAuthorizerMissing()
    {
        var tenant = new TenantId(Ulid.NewUlid());
        var alice = new PrincipalId(Ulid.NewUlid());
        var agent = new AgentId("ops-agent");
        var convId = new ConversationId(Ulid.NewUlid());
        const string Path = "openconnect/v1/messaging/followups";

        ScheduleFollowUpRequest Body(string key) => new(
            convId, alice, agent, DateTimeOffset.UtcNow.AddMinutes(5), 2, key, "evt-" + key);

        // (1) IMessagingConversationStore missing while IFollowUpSchedulerCoordinator and IMessagingAuthorizer are registered
        await using (var noConvStoreHost = await MessagingHostFixture.StartAsync(registerConversationStore: false))
        {
            using var http = noConvStoreHost.CreateAuthenticatedHttpClient(tenant, alice, null);
            var resp = await http.PostAsJsonAsync(Path, Body("fu-no-conv-store"), WireJson);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
            Assert.Equal(0, noConvStoreHost.FollowUpStore.Count);
        }

        // (2) IMessagingAuthorizer missing while IFollowUpSchedulerCoordinator and IMessagingConversationStore are registered
        await using (var noAuthHost = await MessagingHostFixture.StartAsync(registerAuthorizer: false, forceRegisterFollowUpCoordinator: true))
        {
            using var http = noAuthHost.CreateAuthenticatedHttpClient(tenant, alice, null);
            var resp = await http.PostAsJsonAsync(Path, Body("fu-no-auth"), WireJson);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, resp.StatusCode);
            Assert.Equal(0, noAuthHost.FollowUpStore.Count);
        }
    }

    [Fact]
    public async Task AttachmentRoutes_RequireActiveParticipationAndInitiator_AndAllowHappyPath()
    {
        await using var host = await MessagingHostFixture.StartAsync();

        var tenant = new TenantId(Ulid.NewUlid());
        var alice = new PrincipalId(Ulid.NewUlid());
        var mallory = new PrincipalId(Ulid.NewUlid());
        var aliceDevice = new DeviceId(Ulid.NewUlid());
        var malloryDevice = new DeviceId(Ulid.NewUlid());
        await host.SeedVerifiedDeviceAsync(tenant, AppId, alice, aliceDevice, "Alice Device");
        await host.SeedVerifiedDeviceAsync(tenant, AppId, mallory, malloryDevice, "Mallory Device");

        var convId = new ConversationId(Ulid.NewUlid());
        var conversation = new ConversationRecord(
            tenant, AppId, convId, ConversationSecurityProfile.AgentE2EE, ConversationState.Active, 1, 1, 1, DateTimeOffset.UtcNow,
            [new ConversationParticipant(convId, ParticipantKind.Human, alice, null, ParticipantRole.Owner, ParticipantStatus.Active, 1)]);
        await host.ConversationStore.CreateConversationAsync(conversation);

        var payload = Encoding.UTF8.GetBytes("ciphertext");
        var digest = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        using var aliceHttp = host.CreateAuthenticatedHttpClient(tenant, alice, aliceDevice);
        using var malloryHttp = host.CreateAuthenticatedHttpClient(tenant, mallory, malloryDevice);

        // Non-participant cannot reserve an upload.
        var malloryInit = await malloryHttp.PostAsJsonAsync(
            "openconnect/v1/messaging/attachments/init", new InitAttachmentRequest(convId, payload.Length, digest), WireJson);
        Assert.Equal(HttpStatusCode.NotFound, malloryInit.StatusCode);
        Assert.Equal(0, host.AttachmentStore.Count);

        // Participant: init, complete, download.
        var aliceInit = await aliceHttp.PostAsJsonAsync(
            "openconnect/v1/messaging/attachments/init", new InitAttachmentRequest(convId, payload.Length, digest), WireJson);
        Assert.Equal(HttpStatusCode.Created, aliceInit.StatusCode);
        var reserved = (await aliceInit.Content.ReadFromJsonAsync<AttachmentRecord>(WireJson))!;

        // Non-initiator cannot complete.
        var malloryComplete = await malloryHttp.PostAsJsonAsync(
            "openconnect/v1/messaging/attachments/complete",
            new CompleteAttachmentRequest(reserved.AttachmentId, Convert.ToBase64String(payload)), WireJson);
        Assert.Equal(HttpStatusCode.Forbidden, malloryComplete.StatusCode);
        Assert.Equal(AttachmentState.Reserved, host.AttachmentStore.GetState(reserved.AttachmentId));

        // Initiator removed from the conversation cannot complete.
        var removed = conversation with
        {
            Participants = [conversation.Participants[0] with { Status = ParticipantStatus.Removed }]
        };
        await host.ConversationStore.UpdateConversationAsync(removed, conversation.MembershipVersion);
        var removedComplete = await aliceHttp.PostAsJsonAsync(
            "openconnect/v1/messaging/attachments/complete",
            new CompleteAttachmentRequest(reserved.AttachmentId, Convert.ToBase64String(payload)), WireJson);
        Assert.Equal(HttpStatusCode.NotFound, removedComplete.StatusCode);
        Assert.Equal(AttachmentState.Reserved, host.AttachmentStore.GetState(reserved.AttachmentId));
        await host.ConversationStore.UpdateConversationAsync(conversation, removed.MembershipVersion);

        var aliceComplete = await aliceHttp.PostAsJsonAsync(
            "openconnect/v1/messaging/attachments/complete",
            new CompleteAttachmentRequest(reserved.AttachmentId, Convert.ToBase64String(payload)), WireJson);
        Assert.Equal(HttpStatusCode.OK, aliceComplete.StatusCode);
        Assert.Equal(AttachmentState.Committed, host.AttachmentStore.GetState(reserved.AttachmentId));

        var aliceDownload = await aliceHttp.GetAsync($"openconnect/v1/messaging/attachments/{reserved.AttachmentId.Value}");
        Assert.Equal(HttpStatusCode.OK, aliceDownload.StatusCode);
        Assert.Equal(payload, await aliceDownload.Content.ReadAsByteArrayAsync());

        // Non-participant cannot download.
        var malloryDownload = await malloryHttp.GetAsync($"openconnect/v1/messaging/attachments/{reserved.AttachmentId.Value}");
        Assert.Equal(HttpStatusCode.NotFound, malloryDownload.StatusCode);
    }

    [Fact]
    public async Task AttachmentRoutes_FailClosedWith503_WhenConversationStoreMissing()
    {
        await using var host = await MessagingHostFixture.StartAsync(registerConversationStore: false);

        var tenant = new TenantId(Ulid.NewUlid());
        var alice = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        await host.SeedVerifiedDeviceAsync(tenant, AppId, alice, device, "Alice Device");
        using var http = host.CreateAuthenticatedHttpClient(tenant, alice, device);

        var init = await http.PostAsJsonAsync(
            "openconnect/v1/messaging/attachments/init",
            new InitAttachmentRequest(new ConversationId(Ulid.NewUlid()), 16, "0000"), WireJson);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, init.StatusCode);
        Assert.Equal(0, host.AttachmentStore.Count);

        var download = await http.GetAsync($"openconnect/v1/messaging/attachments/{Ulid.NewUlid()}");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, download.StatusCode);

        var complete = await http.PostAsJsonAsync(
            "openconnect/v1/messaging/attachments/complete",
            new CompleteAttachmentRequest(new AttachmentId(Ulid.NewUlid()), Convert.ToBase64String([1])), WireJson);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, complete.StatusCode);
        Assert.Equal(0, host.AttachmentStore.TotalCalls);
    }

    [Fact]
    public async Task AttachmentRoutes_DenyCrossTenantAndCrossApplicationCallers()
    {
        await using var host = await MessagingHostFixture.StartAsync(useAuthenticatedApplicationId: true);

        var tenantA = new TenantId(Ulid.NewUlid());
        var tenantB = new TenantId(Ulid.NewUlid());
        var alice = new PrincipalId(Ulid.NewUlid());
        var crossTenantCaller = new PrincipalId(Ulid.NewUlid());
        var crossAppCaller = new PrincipalId(Ulid.NewUlid());
        var aliceDevice = new DeviceId(Ulid.NewUlid());
        var crossTenantDevice = new DeviceId(Ulid.NewUlid());
        var crossAppDevice = new DeviceId(Ulid.NewUlid());
        const string otherAppId = "other-app";

        await host.SeedVerifiedDeviceAsync(tenantA, AppId, alice, aliceDevice, "Alice Device");
        await host.SeedVerifiedDeviceAsync(tenantB, AppId, crossTenantCaller, crossTenantDevice, "Cross-Tenant Device");
        await host.SeedVerifiedDeviceAsync(tenantA, otherAppId, crossAppCaller, crossAppDevice, "Other-App Device");

        var convId = new ConversationId(Ulid.NewUlid());
        var conversation = new ConversationRecord(
            tenantA, AppId, convId, ConversationSecurityProfile.AgentE2EE, ConversationState.Active, 1, 1, 1, DateTimeOffset.UtcNow,
            [new ConversationParticipant(convId, ParticipantKind.Human, alice, null, ParticipantRole.Owner, ParticipantStatus.Active, 1)]);
        await host.ConversationStore.CreateConversationAsync(conversation);

        var payload = Encoding.UTF8.GetBytes("cross-scope-ciphertext");
        var digest = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();

        using var aliceHttp = host.CreateAuthenticatedHttpClient(tenantA, alice, aliceDevice, AppId);
        using var crossTenantHttp = host.CreateAuthenticatedHttpClient(tenantB, crossTenantCaller, crossTenantDevice, AppId);
        using var crossAppHttp = host.CreateAuthenticatedHttpClient(tenantA, crossAppCaller, crossAppDevice, otherAppId);

        // Cross-tenant and cross-application callers cannot reserve uploads on Alice's conversation.
        var crossTenantInit = await crossTenantHttp.PostAsJsonAsync(
            "openconnect/v1/messaging/attachments/init", new InitAttachmentRequest(convId, payload.Length, digest), WireJson);
        Assert.Equal(HttpStatusCode.NotFound, crossTenantInit.StatusCode);

        var crossAppInit = await crossAppHttp.PostAsJsonAsync(
            "openconnect/v1/messaging/attachments/init", new InitAttachmentRequest(convId, payload.Length, digest), WireJson);
        Assert.Equal(HttpStatusCode.NotFound, crossAppInit.StatusCode);
        Assert.Equal(0, host.AttachmentStore.Count);

        // Alice reserves an upload; neither cross-tenant nor cross-application callers can complete it.
        var aliceInit = await aliceHttp.PostAsJsonAsync(
            "openconnect/v1/messaging/attachments/init", new InitAttachmentRequest(convId, payload.Length, digest), WireJson);
        Assert.Equal(HttpStatusCode.Created, aliceInit.StatusCode);
        var reserved = (await aliceInit.Content.ReadFromJsonAsync<AttachmentRecord>(WireJson))!;

        var crossTenantComplete = await crossTenantHttp.PostAsJsonAsync(
            "openconnect/v1/messaging/attachments/complete",
            new CompleteAttachmentRequest(reserved.AttachmentId, Convert.ToBase64String(payload)), WireJson);
        Assert.True(crossTenantComplete.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden);
        Assert.Equal(AttachmentState.Reserved, host.AttachmentStore.GetState(reserved.AttachmentId));

        var crossAppComplete = await crossAppHttp.PostAsJsonAsync(
            "openconnect/v1/messaging/attachments/complete",
            new CompleteAttachmentRequest(reserved.AttachmentId, Convert.ToBase64String(payload)), WireJson);
        Assert.True(crossAppComplete.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden);
        Assert.Equal(AttachmentState.Reserved, host.AttachmentStore.GetState(reserved.AttachmentId));

        // Alice completes the upload; neither cross-tenant nor cross-application callers can download it.
        var aliceComplete = await aliceHttp.PostAsJsonAsync(
            "openconnect/v1/messaging/attachments/complete",
            new CompleteAttachmentRequest(reserved.AttachmentId, Convert.ToBase64String(payload)), WireJson);
        Assert.Equal(HttpStatusCode.OK, aliceComplete.StatusCode);
        Assert.Equal(AttachmentState.Committed, host.AttachmentStore.GetState(reserved.AttachmentId));

        var crossTenantDownload = await crossTenantHttp.GetAsync($"openconnect/v1/messaging/attachments/{reserved.AttachmentId.Value}");
        Assert.Equal(HttpStatusCode.NotFound, crossTenantDownload.StatusCode);

        var crossAppDownload = await crossAppHttp.GetAsync($"openconnect/v1/messaging/attachments/{reserved.AttachmentId.Value}");
        Assert.Equal(HttpStatusCode.NotFound, crossAppDownload.StatusCode);
    }

    [Fact]
    public async Task MissingAuthorizerOrDeviceStore_FailsClosedWith503_AndZeroStoreEffects()
    {
        await using var host = await MessagingHostFixture.StartAsync(registerAuthorizer: false, registerDeviceStore: false);

        var tenant = new TenantId(Ulid.NewUlid());
        var alice = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        var convId = new ConversationId(Ulid.NewUlid());
        var attId = new AttachmentId(Ulid.NewUlid());

        using var http = host.CreateAuthenticatedHttpClient(tenant, alice, device);

        var initResp = await http.PostAsJsonAsync(
            "openconnect/v1/messaging/attachments/init",
            new InitAttachmentRequest(convId, 16, "0000"),
            WireJson);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, initResp.StatusCode);
        Assert.Equal(0, host.AttachmentStore.Count);

        var completeResp = await http.PostAsJsonAsync(
            "openconnect/v1/messaging/attachments/complete",
            new CompleteAttachmentRequest(attId, Convert.ToBase64String([1, 2, 3])),
            WireJson);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, completeResp.StatusCode);

        var downloadResp = await http.GetAsync($"openconnect/v1/messaging/attachments/{attId.Value}");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, downloadResp.StatusCode);

        var pubKeyResp = await http.PostAsJsonAsync(
            "openconnect/v1/messaging/keys/packages",
            new PublishKeyPackageRequest("mls.v1", Convert.ToBase64String([1, 2, 3]), device),
            WireJson);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, pubKeyResp.StatusCode);
        Assert.Equal(0, host.KeyPackageStore.Count);

        var consumeKeyResp = await http.GetAsync($"openconnect/v1/messaging/keys/packages?principalId={alice.Value}");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, consumeKeyResp.StatusCode);

        var pushResp = await http.PostAsJsonAsync(
            $"openconnect/v1/devices/{device.Value}/push",
            new RegisterPushRequest(PushProviderKind.Fcm, "handle-1", true),
            WireJson);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, pushResp.StatusCode);
        Assert.Equal(0, host.PushStore.Count);
    }

    [Fact]
    public void SharedContractFixtures_DeserializeCleanlyWithMessagingJsonOptions()
    {
        var fixtureDir = FindContractsFixtureDirectory();

        T Load<T>(string fileName)
        {
            var json = File.ReadAllText(Path.Combine(fixtureDir, fileName));
            var parsed = JsonSerializer.Deserialize<T>(json, WireJson);
            Assert.NotNull(parsed);
            return parsed!;
        }

        var compat = Load<MessagingCompatibilityInfo>("compatibility-response-valid.json");
        Assert.Equal("openconnect.messaging.v1", compat.ContractVersion);
        Assert.Equal("Claims Workspace", compat.ApplicationDisplayName);
        Assert.Contains("messaging.inapp.send", compat.Capabilities);

        var createConv = Load<CreateMessagingConversationRequest>("create-conversation-request-valid.json");
        Assert.Equal(ConversationSecurityProfile.AgentE2EE, createConv.SecurityProfile);
        Assert.Single(createConv.InitialParticipants);

        var discover = Load<MessagingPagedListResponse<OperationalAgentDiscoveryItem>>("discover-agents-response-valid.json");
        Assert.Equal(1, discover.Total);
        Assert.Single(discover.Items);

        var messages = Load<MessagingMessagePageResponse>("list-messages-response-valid.json");
        Assert.Single(messages.Items);
        Assert.Equal("opaque-cursor-v1", messages.NextCursor);

        var receipt = Load<RecordMessageReceiptRequest>("record-receipt-request-valid.json");
        Assert.Equal(MessageReceiptKind.Delivered, receipt.Kind);
        Assert.NotEqual(default, receipt.ConversationId.Value);

        var acceptCall = Load<AcceptMessagingCallResponse>("accept-call-response-valid.json");
        Assert.Equal(CallState.Accepted, acceptCall.Call.State);
        Assert.Equal("short-lived-admission-token", acceptCall.AdmissionToken);

        var completeEnroll = Load<CompleteEnrollmentRequest>("complete-enrollment-request-valid.json");
        Assert.NotEqual(default, completeEnroll.TenantId.Value);
        Assert.NotEqual(default, completeEnroll.DeviceId.Value);

        var pushReq = Load<RegisterPushRequest>("register-push-request-valid.json");
        Assert.Equal(PushProviderKind.Fcm, pushReq.Provider);
        Assert.Equal("protected-handle-opaque-v1", pushReq.ProtectedTokenHandle);
    }

    private static string FindContractsFixtureDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "contracts", "fixtures", "imessaging");
            if (Directory.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate contracts/fixtures/imessaging directory.");
    }

    private static string FormatToken(TenantId tenantId, PrincipalId principalId, DeviceId? deviceId) =>
        deviceId.HasValue
            ? $"{tenantId.Value}:{principalId.Value}:{deviceId.Value.Value}"
            : $"{tenantId.Value}:{principalId.Value}";

    private sealed class MessagingHostFixture : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public Uri BaseAddress { get; }
        public TestAuthorizer Authorizer { get; }
        public TestRecipientResolver RecipientResolver { get; }
        public TestAgentDiscoveryAuthorizer AgentDiscovery { get; }
        public InMemoryDeviceStore DeviceStore { get; }
        public InMemoryFollowUpStore FollowUpStore { get; }
        public InMemoryAttachmentStore AttachmentStore { get; }
        public IMessagingConversationStore ConversationStore { get; }
        public InMemoryKeyPackageStore KeyPackageStore { get; }
        public InMemoryPushStore PushStore { get; }
        public MessagingRealtimeHub RealtimeHub => _app.Services.GetRequiredService<MessagingRealtimeHub>();
        public IMessagingCompositeEventReplayStore ReplayStore => _app.Services.GetRequiredService<IMessagingCompositeEventReplayStore>();
        public IFollowUpSchedulerCoordinator FollowUpCoordinator => _app.Services.GetRequiredService<IFollowUpSchedulerCoordinator>();

        private MessagingHostFixture(
            WebApplication app,
            Uri baseAddress,
            TestAuthorizer authorizer,
            TestRecipientResolver recipientResolver,
            TestAgentDiscoveryAuthorizer agentDiscovery,
            InMemoryDeviceStore deviceStore,
            InMemoryFollowUpStore followUpStore,
            InMemoryAttachmentStore attachmentStore,
            IMessagingConversationStore conversationStore,
            InMemoryKeyPackageStore keyPackageStore,
            InMemoryPushStore pushStore)
        {
            _app = app;
            BaseAddress = baseAddress;
            Authorizer = authorizer;
            RecipientResolver = recipientResolver;
            AgentDiscovery = agentDiscovery;
            DeviceStore = deviceStore;
            FollowUpStore = followUpStore;
            AttachmentStore = attachmentStore;
            ConversationStore = conversationStore;
            KeyPackageStore = keyPackageStore;
            PushStore = pushStore;
        }

        public static async Task<MessagingHostFixture> StartAsync(
            bool registerAuthorizer = true,
            bool registerDeviceStore = true,
            bool registerConversationStore = true,
            bool forceRegisterFollowUpCoordinator = false,
            int maxKeyPackageConsumptionsPerMinute = 60,
            TimeSpan? deviceValidationInterval = null,
            bool useAuthenticatedApplicationId = false,
            long? maxRequestBodyBytes = null,
            long? maxAttachmentBytes = null,
            long? maxServerBodyBytes = null)
        {
            var authorizer = new TestAuthorizer();
            var recipientResolver = new TestRecipientResolver();
            var agentDiscovery = new TestAgentDiscoveryAuthorizer();
            var convStore = new InMemoryConversationAndReplayStore();
            var deviceStore = new InMemoryDeviceStore();
            var callStore = new InMemoryCallStore();
            var followUpStore = new InMemoryFollowUpStore();
            var attachmentStore = new InMemoryAttachmentStore();
            var keyPackageStore = new InMemoryKeyPackageStore();
            var pushStore = new InMemoryPushStore();
            var crypto = new MessagingCryptoEnvelopeService();
            var tokenIssuer = new TestMobileTokenIssuer();

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.ConfigureKestrel(k =>
            {
                k.Listen(IPAddress.Loopback, 0);
                if (maxServerBodyBytes is { } serverLimit)
                    k.Limits.MaxRequestBodySize = serverLimit;
            });
            builder.Services.AddAuthentication(FixtureScheme)
                .AddScheme<AuthenticationSchemeOptions, TestBearerAuthHandler>(FixtureScheme, _ => { });
            builder.Services.AddAuthorization();
            builder.Services.AddSingleton<InMemorySessionStore>();
            builder.Services.AddOpenConnectMessagingHosting(o =>
            {
                o.Enabled = true;
                o.ApplicationId = AppId;
                o.UseAuthenticatedApplicationId = useAuthenticatedApplicationId;
                o.CursorSigningKey = Enumerable.Repeat((byte)7, 32).ToArray();
                o.CompanyDisplayName = "Acme Insurance";
                o.ApplicationDisplayName = "Claims Workspace";
                o.Issuer = "https://auth.company.example";
                o.Audience = "openconnect-messaging";
                o.MaxKeyPackageConsumptionsPerMinute = maxKeyPackageConsumptionsPerMinute;
                if (maxRequestBodyBytes is { } bodyLimit)
                    o.MaxRequestBodyBytes = bodyLimit;
                if (maxAttachmentBytes is { } attachmentLimit)
                    o.MaxAttachmentBytes = attachmentLimit;
                if (deviceValidationInterval is { } interval)
                    o.WebSocketDeviceValidationInterval = interval;
            });

            builder.Services.AddSingleton<IMessagingWorkerClient>(new ReadyWorkerClient());
            builder.Services.AddSingleton<IAgentDiscoveryAuthorizer>(agentDiscovery);
            if (registerConversationStore)
                builder.Services.AddSingleton<IMessagingConversationStore>(convStore);
            builder.Services.AddSingleton<IMessagingEventReplayStore>(convStore);
            builder.Services.AddSingleton<IMessagingCompositeEventReplayStore>(convStore);
            builder.Services.AddSingleton<IMessagingCallStore>(callStore);
            builder.Services.AddSingleton<IFollowUpStore>(followUpStore);
            builder.Services.AddSingleton<IMessagingAttachmentStore>(attachmentStore);
            builder.Services.AddSingleton<IMessagingKeyPackageStore>(keyPackageStore);
            builder.Services.AddSingleton<IMessagingPushRegistrationStore>(pushStore);
            builder.Services.AddSingleton<IMessagingCryptoProvider>(crypto);
            builder.Services.AddSingleton<IMobileTokenIssuer>(tokenIssuer);
            builder.Services.AddSingleton<IDeviceEnrollmentAuthorizer>(new AllowEnrollmentAuthorizer());
            builder.Services.AddSingleton<IMessagingRecipientResolver>(recipientResolver);

            if (registerDeviceStore)
            {
                builder.Services.AddSingleton<IDeviceEnrollmentStore>(deviceStore);
                builder.Services.AddSingleton<IDeviceEnrollmentCoordinator>(sp =>
                    new DeviceEnrollmentCoordinator(
                        deviceStore,
                        sp.GetRequiredService<IDeviceEnrollmentAuthorizer>(),
                        tokenIssuer,
                        crypto));
            }

            if (registerAuthorizer)
            {
                builder.Services.AddSingleton<IMessagingAuthorizer>(authorizer);
                builder.Services.AddSingleton<IMessagingCoordinator>(_ =>
                    new ConversationCoordinator(convStore, authorizer, recipientResolver));
                builder.Services.AddSingleton<IMessagingCallCoordinator>(_ =>
                    new MessagingCallCoordinator(callStore, convStore, authorizer));
                builder.Services.AddSingleton<IFollowUpSchedulerCoordinator>(_ =>
                    new FollowUpSchedulerCoordinator(followUpStore, convStore, authorizer));
            }
            else if (forceRegisterFollowUpCoordinator)
            {
                builder.Services.AddSingleton<IFollowUpSchedulerCoordinator>(_ =>
                    new FollowUpSchedulerCoordinator(followUpStore, convStore, authorizer));
            }

            var app = builder.Build();
            app.UseWebSockets();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapOpenConnectMessaging();
            await app.StartAsync();

            var address = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!
                .Addresses.Single();

            return new MessagingHostFixture(
                app,
                new Uri(address.TrimEnd('/') + "/"),
                authorizer,
                recipientResolver,
                agentDiscovery,
                deviceStore,
                followUpStore,
                attachmentStore,
                convStore,
                keyPackageStore,
                pushStore);
        }

        public void SeedHuman(TenantId tenantId, string appId, PrincipalId principalId) =>
            RecipientResolver.AddHuman(new MessagingActor(tenantId, appId, ParticipantKind.Human, PrincipalId: principalId));

        public void SeedAgent(TenantId tenantId, string appId, AgentId agentId, string displayName, string description)
        {
            RecipientResolver.AddAgent(new MessagingActor(tenantId, appId, ParticipantKind.Agent, AgentId: agentId));
            AgentDiscovery.AddAgent(tenantId, appId, new OperationalAgentDiscoveryItem(agentId, displayName, description, null, [MessagingCapabilityIds.InAppSend], true));
        }

        public ValueTask<DeviceRecord> SeedVerifiedDeviceAsync(
            TenantId tenantId,
            string appId,
            PrincipalId principalId,
            DeviceId deviceId,
            string displayName,
            bool revoked = false)
        {
            var now = DateTimeOffset.UtcNow;
            var record = new DeviceRecord(
                tenantId,
                appId,
                principalId,
                deviceId,
                DevicePlatform.Desktop,
                displayName,
                Convert.ToBase64String(new byte[32]),
                "fp-" + deviceId.Value,
                revoked ? DeviceStatus.Revoked : DeviceStatus.Verified,
                now,
                now,
                revoked ? now : null);
            return DeviceStore.UpsertDeviceAsync(record);
        }

        public HttpClient CreateAuthenticatedHttpClient(
            TenantId tenantId,
            PrincipalId principalId,
            DeviceId? deviceId,
            string? applicationId = null)
        {
            if (applicationId is not null && !deviceId.HasValue)
                throw new ArgumentException("DeviceId is required when specifying an explicit applicationId.", nameof(deviceId));

            var token = applicationId is null
                ? FormatToken(tenantId, principalId, deviceId)
                : FormatToken(tenantId, principalId, deviceId) + ":" + applicationId;

            var client = new HttpClient { BaseAddress = BaseAddress };
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(FixtureScheme, token);
            return client;
        }

        public async ValueTask DisposeAsync()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            { await _app.StopAsync(cts.Token); }
            finally { await _app.DisposeAsync(); }
        }
    }

    private sealed class TestBearerAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue("Authorization", out var headerValues))
                return Task.FromResult(AuthenticateResult.NoResult());

            var header = headerValues.FirstOrDefault();
            if (string.IsNullOrWhiteSpace(header) || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(AuthenticateResult.NoResult());

            var token = header["Bearer ".Length..].Trim();
            var parts = token.Split(':', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2)
                return Task.FromResult(AuthenticateResult.Fail("Invalid fixture bearer token."));

            var claims = new List<Claim>
            {
                new("tenant_id", parts[0]),
                new(ClaimTypes.NameIdentifier, parts[1]),
                new("sub", parts[1]),
                new("iss", "https://auth.company.example"),
                new("application_id", parts.Length >= 4 ? parts[3] : AppId)
            };
            if (parts.Length >= 3)
                claims.Add(new Claim("device_id", parts[2]));
            if (parts.Length >= 5)
                claims.Add(new Claim("exp", parts[4]));

            var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
        }
    }

    private sealed class ReadyWorkerClient : IMessagingWorkerClient
    {
        public ValueTask<MessagingWorkerResult> ExecuteAsync(MessagingWorkerCommand command, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new MessagingWorkerResult("1", command.TaskId, command.Kind, true));

        public ValueTask<MessagingWorkerReadiness> CheckReadinessAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new MessagingWorkerReadiness(true, [MessagingCapabilityIds.InAppSend, MessagingCapabilityIds.InAppReceive, MessagingCapabilityIds.DeviceEnrollment]));
    }

    private sealed class TestAuthorizer : IMessagingAuthorizer
    {
        public PrincipalId? DenyPrincipal { get; set; }
        public AgentId? DenyFollowUpTargetAgent { get; set; }
        public MessagingActor? LastFollowUpTargetAgent { get; private set; }

        public ValueTask<MessagingAuthorizationDecision> AuthorizeAsync(
            MessagingActor actor,
            MessagingPermission permission,
            ConversationId? conversationId = null,
            MessagingActor? target = null,
            CancellationToken cancellationToken = default)
        {
            if (permission == MessagingPermission.FollowUp && target is { Kind: ParticipantKind.Agent })
                LastFollowUpTargetAgent = target;
            if (permission == MessagingPermission.FollowUp && DenyFollowUpTargetAgent.HasValue &&
                target is { Kind: ParticipantKind.Agent } && target.AgentId == DenyFollowUpTargetAgent.Value)
                return ValueTask.FromResult(new MessagingAuthorizationDecision(false, ErrorCodes.Unauthorized, "Agent follow-up denied by test policy."));
            if (DenyPrincipal.HasValue && actor.PrincipalId == DenyPrincipal.Value)
                return ValueTask.FromResult(new MessagingAuthorizationDecision(false, ErrorCodes.Unauthorized, "Denied by test policy."));
            return ValueTask.FromResult(new MessagingAuthorizationDecision(true));
        }
    }

    private sealed class AllowEnrollmentAuthorizer : IDeviceEnrollmentAuthorizer
    {
        public ValueTask<MessagingAuthorizationDecision> AuthorizeInitiateAsync(TenantId tenantId, string applicationId, PrincipalId principalId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new MessagingAuthorizationDecision(true));
        public ValueTask<MessagingAuthorizationDecision> AuthorizeConfirmAsync(TenantId tenantId, string applicationId, PrincipalId principalId, EnrollmentId enrollmentId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new MessagingAuthorizationDecision(true));
        public ValueTask<MessagingAuthorizationDecision> AuthorizeRevokeAsync(TenantId tenantId, string applicationId, PrincipalId principalId, DeviceId deviceId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new MessagingAuthorizationDecision(true));
    }

    private sealed class TestRecipientResolver : IMessagingRecipientResolver
    {
        private readonly ConcurrentDictionary<(TenantId, string, PrincipalId), MessagingActor> _humans = new();
        private readonly ConcurrentDictionary<(TenantId, string, AgentId), MessagingActor> _agents = new();

        public void AddHuman(MessagingActor actor) => _humans[(actor.TenantId, actor.ApplicationId, actor.PrincipalId!.Value)] = actor;
        public void AddAgent(MessagingActor actor) => _agents[(actor.TenantId, actor.ApplicationId, actor.AgentId!.Value)] = actor;

        public ValueTask<MessagingActor?> ResolveHumanAsync(TenantId tenantId, string applicationId, PrincipalId principalId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_humans.TryGetValue((tenantId, applicationId, principalId), out var a) ? a : null);

        public ValueTask<MessagingActor?> ResolveAgentAsync(TenantId tenantId, string applicationId, AgentId agentId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_agents.TryGetValue((tenantId, applicationId, agentId), out var a) ? a : null);
    }

    private sealed class TestAgentDiscoveryAuthorizer : IAgentDiscoveryAuthorizer
    {
        private readonly ConcurrentDictionary<(TenantId, string), List<OperationalAgentDiscoveryItem>> _items = new();

        public void AddAgent(TenantId tenantId, string appId, OperationalAgentDiscoveryItem item)
        {
            var list = _items.GetOrAdd((tenantId, appId), _ => []);
            lock (list)
                list.Add(item);
        }

        public ValueTask<IReadOnlyList<OperationalAgentDiscoveryItem>> GetAuthorizedAgentsAsync(TenantId tenantId, string applicationId, PrincipalId principalId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<OperationalAgentDiscoveryItem>>(
                _items.TryGetValue((tenantId, applicationId), out var list) ? list.ToArray() : []);
    }

    private sealed class TestMobileTokenIssuer : IMobileTokenIssuer
    {
        public ValueTask<MobileTokenBundle> IssueAsync(TenantId tenantId, string applicationId, PrincipalId principalId, DeviceId deviceId, string issuer, string subject, string audience, CancellationToken cancellationToken = default)
        {
            var now = DateTimeOffset.UtcNow;
            return ValueTask.FromResult(new MobileTokenBundle(
                $"acc-{Ulid.NewUlid()}", now.AddMinutes(15),
                $"ref-{Ulid.NewUlid()}", now.AddDays(7),
                new RefreshGrantId(Ulid.NewUlid()), $"fam-{Ulid.NewUlid()}", deviceId));
        }

        public ValueTask<MobileTokenBundle> RotateAsync(RefreshGrantRecord existingGrant, CancellationToken cancellationToken = default)
        {
            var now = DateTimeOffset.UtcNow;
            return ValueTask.FromResult(new MobileTokenBundle(
                $"acc-{Ulid.NewUlid()}", now.AddMinutes(15),
                $"ref-{Ulid.NewUlid()}", now.AddDays(7),
                new RefreshGrantId(Ulid.NewUlid()), existingGrant.FamilyId, existingGrant.DeviceId));
        }
    }

    private sealed class InMemoryConversationAndReplayStore : IMessagingConversationStore, IMessagingEventReplayStore, IMessagingCompositeEventReplayStore
    {
        public List<MessagingEventEnvelope> Events { get; } = [];
        private readonly ConcurrentDictionary<ConversationId, ConversationRecord> _conversations = new();
        private readonly ConcurrentDictionary<MessageId, MessageRecord> _messages = new();
        private readonly ConcurrentDictionary<(MessageId, DeviceId), MessageReceiptRecord> _receipts = new();

        public ValueTask<ConversationRecord> CreateConversationAsync(ConversationRecord conversation, CancellationToken cancellationToken = default)
        {
            _conversations[conversation.ConversationId] = conversation;
            return ValueTask.FromResult(conversation);
        }

        public ValueTask<ConversationRecord?> GetConversationAsync(TenantId tenantId, ConversationId conversationId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_conversations.TryGetValue(conversationId, out var c) && c.TenantId == tenantId ? c : null);

        public ValueTask<ConversationRecord> UpdateConversationAsync(ConversationRecord conversation, long expectedMembershipVersion, CancellationToken cancellationToken = default)
        {
            _conversations[conversation.ConversationId] = conversation;
            return ValueTask.FromResult(conversation);
        }

        public ValueTask<MessageRecord?> GetMessageByClientOperationIdAsync(TenantId tenantId, ConversationId conversationId, string clientOperationId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_messages.Values.FirstOrDefault(m => m.TenantId == tenantId && m.ConversationId == conversationId && m.ClientOperationId == clientOperationId));

        public ValueTask<MessageRecord> CommitMessageAsync(MessageRecord message, CancellationToken cancellationToken = default)
        {
            _messages[message.MessageId] = message;
            if (_conversations.TryGetValue(message.ConversationId, out var c))
                _conversations[message.ConversationId] = c with { NextSequence = Math.Max(c.NextSequence, message.Sequence + 1) };
            return ValueTask.FromResult(message);
        }

        public ValueTask<MessageRecord?> GetMessageAsync(TenantId tenantId, ConversationId conversationId, MessageId messageId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_messages.TryGetValue(messageId, out var m) && m.TenantId == tenantId && m.ConversationId == conversationId ? m : null);

        public ValueTask<MessageReceiptRecord?> GetReceiptAsync(TenantId tenantId, MessageId messageId, DeviceId deviceId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_receipts.TryGetValue((messageId, deviceId), out var r) && r.TenantId == tenantId ? r : null);

        public ValueTask<MessageReceiptRecord> UpsertReceiptAsync(MessageReceiptRecord receipt, CancellationToken cancellationToken = default)
        {
            _receipts[(receipt.MessageId, receipt.DeviceId)] = receipt;
            return ValueTask.FromResult(receipt);
        }

        public ValueTask<IReadOnlyList<ConversationRecord>> ListConversationsAsync(TenantId tenantId, PrincipalId principalId, int limit, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<ConversationRecord>>(
                _conversations.Values
                    .Where(c => c.TenantId == tenantId && c.Participants.Any(p => p.Kind == ParticipantKind.Human && p.PrincipalId == principalId && p.Status == ParticipantStatus.Active))
                    .Take(limit)
                    .ToArray());

        public ValueTask<IReadOnlyList<MessageRecord>> ListMessagesAsync(TenantId tenantId, ConversationId conversationId, long afterSequence, int limit, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<MessageRecord>>(
                _messages.Values
                    .Where(m => m.TenantId == tenantId && m.ConversationId == conversationId && m.Sequence > afterSequence)
                    .OrderBy(m => m.Sequence)
                    .Take(limit)
                    .ToArray());

        public ValueTask<IReadOnlyList<MessagingEventEnvelope>> ReplayEventsAsync(TenantId tenantId, PrincipalId principalId, DeviceId? deviceId, long afterSequence, int limit, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<MessagingEventEnvelope>>([]);

        public ValueTask<IReadOnlyList<MessagingEventEnvelope>> ReplayAsync(TenantId tenantId, string applicationId, PrincipalId principalId, DeviceId? deviceId, IReadOnlyDictionary<string, long> positions, int limit, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<MessagingEventEnvelope>>(Events.Where(e => e.TenantId == tenantId && e.ConversationId is { } c && (!positions.TryGetValue(c.Value.ToString(), out var previous) || e.Sequence > previous)).Take(limit).ToArray());
    }

    private sealed class InMemoryDeviceStore : IDeviceEnrollmentStore
    {
        public volatile bool FailReads;
        public TaskCompletionSource<DeviceRecord?>? StalledRead;
        private readonly ConcurrentDictionary<EnrollmentId, DeviceEnrollmentRecord> _enrollments = new();
        private readonly ConcurrentDictionary<DeviceId, DeviceRecord> _devices = new();
        private readonly ConcurrentDictionary<RefreshGrantId, RefreshGrantRecord> _grants = new();

        public ValueTask<DeviceEnrollmentRecord> CreateEnrollmentAsync(DeviceEnrollmentRecord enrollment, CancellationToken cancellationToken = default)
        {
            _enrollments[enrollment.EnrollmentId] = enrollment;
            return ValueTask.FromResult(enrollment);
        }

        public ValueTask<DeviceEnrollmentRecord?> GetEnrollmentAsync(TenantId tenantId, EnrollmentId enrollmentId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_enrollments.TryGetValue(enrollmentId, out var e) && e.TenantId == tenantId ? e : null);

        public ValueTask<DeviceEnrollmentRecord?> GetEnrollmentByTokenHashAsync(string tokenHashSha256, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_enrollments.Values.FirstOrDefault(e => e.TokenHashSha256 == tokenHashSha256));

        public ValueTask<bool> TryUpdateEnrollmentAsync(DeviceEnrollmentRecord updated, EnrollmentState expectedState, CancellationToken cancellationToken = default)
        {
            lock (_enrollments)
            {
                if (!_enrollments.TryGetValue(updated.EnrollmentId, out var cur) || cur.State != expectedState)
                    return ValueTask.FromResult(false);
                _enrollments[updated.EnrollmentId] = updated;
                return ValueTask.FromResult(true);
            }
        }

        public ValueTask<DeviceRecord> UpsertDeviceAsync(DeviceRecord device, CancellationToken cancellationToken = default)
        {
            _devices[device.DeviceId] = device;
            return ValueTask.FromResult(device);
        }

        public ValueTask<DeviceRecord?> GetDeviceAsync(TenantId tenantId, DeviceId deviceId, CancellationToken cancellationToken = default) =>
            FailReads ? throw new InvalidOperationException("Device store unavailable") :
            StalledRead is { } stalled ? new ValueTask<DeviceRecord?>(stalled.Task) :
            ValueTask.FromResult(_devices.TryGetValue(deviceId, out var d) && d.TenantId == tenantId ? d : null);

        public ValueTask<IReadOnlyList<DeviceRecord>> ListDevicesAsync(TenantId tenantId, PrincipalId principalId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<DeviceRecord>>(_devices.Values.Where(d => d.TenantId == tenantId && d.PrincipalId == principalId).ToArray());

        public ValueTask<RefreshGrantRecord> CreateRefreshGrantAsync(RefreshGrantRecord grant, CancellationToken cancellationToken = default)
        {
            _grants[grant.GrantId] = grant;
            return ValueTask.FromResult(grant);
        }

        public ValueTask<RefreshGrantRecord?> GetRefreshGrantByTokenHashAsync(string tokenHashSha256, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_grants.Values.FirstOrDefault(g => g.TokenHashSha256 == tokenHashSha256));

        public ValueTask<bool> TryUpdateRefreshGrantAsync(RefreshGrantRecord updated, RefreshGrantStatus expectedStatus, CancellationToken cancellationToken = default)
        {
            lock (_grants)
            {
                if (!_grants.TryGetValue(updated.GrantId, out var cur) || cur.Status != expectedStatus)
                    return ValueTask.FromResult(false);
                _grants[updated.GrantId] = updated;
                return ValueTask.FromResult(true);
            }
        }

        public ValueTask RevokeRefreshFamilyAsync(TenantId tenantId, string familyId, DateTimeOffset revokedAt, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask RevokeAllDeviceRefreshGrantsAsync(TenantId tenantId, DeviceId deviceId, DateTimeOffset revokedAt, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;

        public ValueTask RevokeDevicePushRegistrationsAsync(TenantId tenantId, DeviceId deviceId, DateTimeOffset revokedAt, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
    }

    private sealed class InMemoryCallStore : IMessagingCallStore
    {
        private readonly ConcurrentDictionary<CallId, MessagingCallRecord> _calls = new();

        public ValueTask<MessagingCallRecord> CreateCallAsync(MessagingCallRecord call, CancellationToken cancellationToken = default)
        {
            _calls[call.CallId] = call;
            return ValueTask.FromResult(call);
        }

        public ValueTask<MessagingCallRecord?> GetCallAsync(TenantId tenantId, CallId callId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_calls.TryGetValue(callId, out var c) && c.TenantId == tenantId ? c : null);

        public ValueTask<IReadOnlyList<MessagingCallRecord>> GetActiveCallsForConversationAsync(TenantId tenantId, ConversationId conversationId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<MessagingCallRecord>>(_calls.Values.Where(c => c.TenantId == tenantId && c.ConversationId == conversationId && !MessagingCallCoordinator.IsTerminalState(c.State)).ToArray());

        public ValueTask<bool> TryTransitionCallAsync(MessagingCallRecord updated, CallState expectedState, CancellationToken cancellationToken = default)
        {
            lock (_calls)
            {
                if (!_calls.TryGetValue(updated.CallId, out var cur) || cur.State != expectedState)
                    return ValueTask.FromResult(false);
                _calls[updated.CallId] = updated;
                return ValueTask.FromResult(true);
            }
        }
    }

    private sealed class InMemoryFollowUpStore : IFollowUpStore
    {
        private readonly ConcurrentDictionary<FollowUpId, FollowUpRecord> _items = new();
        private readonly ConcurrentDictionary<ContinuationId, ContinuationRecord> _continuations = new();

        public int Count => _items.Count;
        public IEnumerable<FollowUpRecord> Items => _items.Values;

        public ValueTask<FollowUpRecord> CreateFollowUpAsync(FollowUpRecord followUp, CancellationToken cancellationToken = default)
        {
            _items[followUp.FollowUpId] = followUp;
            return ValueTask.FromResult(followUp);
        }

        public ValueTask<FollowUpRecord?> GetFollowUpAsync(TenantId tenantId, FollowUpId followUpId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_items.TryGetValue(followUpId, out var f) && f.TenantId == tenantId ? f : null);

        public ValueTask<IReadOnlyList<FollowUpRecord>> ClaimDueFollowUpsAsync(DateTimeOffset utcNow, string leaseOwner, TimeSpan leaseDuration, int maxBatchSize, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<FollowUpRecord>>([]);

        public ValueTask<bool> TryTransitionFollowUpAsync(FollowUpRecord updated, FollowUpState expectedState, long expectedLeaseFence, CancellationToken cancellationToken = default)
        {
            lock (_items)
            {
                if (!_items.TryGetValue(updated.FollowUpId, out var cur) || cur.State != expectedState || cur.LeaseFence != expectedLeaseFence)
                    return ValueTask.FromResult(false);
                _items[updated.FollowUpId] = updated;
                return ValueTask.FromResult(true);
            }
        }

        public ValueTask<IReadOnlyList<FollowUpRecord>> GetActiveFollowUpsForConversationAsync(TenantId tenantId, ConversationId conversationId, PrincipalId recipientPrincipalId, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<IReadOnlyList<FollowUpRecord>>(
                _items.Values.Where(f => f.TenantId == tenantId && f.ConversationId == conversationId && f.RecipientPrincipalId == recipientPrincipalId &&
                    f.State is FollowUpState.Scheduled or FollowUpState.Claimed or FollowUpState.Authorized or FollowUpState.Dispatched or FollowUpState.Waiting).ToArray());

        public ValueTask<ContinuationRecord> CreateContinuationAsync(ContinuationRecord continuation, CancellationToken cancellationToken = default)
        {
            _continuations[continuation.ContinuationId] = continuation;
            return ValueTask.FromResult(continuation);
        }
    }

    private sealed class InMemoryAttachmentStore : IMessagingAttachmentStore
    {
        private readonly ConcurrentDictionary<AttachmentId, (AttachmentRecord Meta, byte[]? Bytes)> _items = new();
        private int _initCalls;
        private int _completeCalls;
        private int _downloadCalls;
        public int Count => _items.Count;
        public int TotalCalls => Volatile.Read(ref _initCalls) + Volatile.Read(ref _completeCalls) + Volatile.Read(ref _downloadCalls);
        public AttachmentState GetState(AttachmentId id) => _items[id].Meta.State;

        public ValueTask<AttachmentRecord> InitUploadAsync(TenantId tenantId, ConversationId conversationId, long encryptedSizeBytes, string encryptedDigestSha256, TimeSpan expiry, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _initCalls);
            var now = DateTimeOffset.UtcNow;
            var id = new AttachmentId(Ulid.NewUlid());
            var record = new AttachmentRecord(tenantId, id, conversationId, $"{tenantId.Value}/{id.Value}", "v1", encryptedSizeBytes, encryptedDigestSha256, AttachmentState.Reserved, now, now.Add(expiry));
            _items[id] = (record, null);
            return ValueTask.FromResult(record);
        }

        public ValueTask<AttachmentRecord> CompleteUploadAsync(TenantId tenantId, AttachmentId attachmentId, ReadOnlyMemory<byte> encryptedBytes, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _completeCalls);
            if (!_items.TryGetValue(attachmentId, out var entry) || entry.Meta.TenantId != tenantId)
                throw new MessagingDomainException(ErrorCodes.ConversationNotFound, "Attachment reservation not found.", 404);
            var committed = entry.Meta with { State = AttachmentState.Committed };
            _items[attachmentId] = (committed, encryptedBytes.ToArray());
            return ValueTask.FromResult(committed);
        }

        public ValueTask<MessagingAttachmentDownload?> DownloadAsync(TenantId tenantId, AttachmentId attachmentId, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _downloadCalls);
            if (!_items.TryGetValue(attachmentId, out var entry) || entry.Meta.TenantId != tenantId || entry.Bytes is null)
                return ValueTask.FromResult<MessagingAttachmentDownload?>(null);
            return ValueTask.FromResult<MessagingAttachmentDownload?>(new MessagingAttachmentDownload(entry.Meta, entry.Bytes));
        }
    }

    private sealed class InMemoryKeyPackageStore : IMessagingKeyPackageStore
    {
        private readonly List<DeviceKeyPackage> _packages = [];
        public int Count { get { lock (_packages) return _packages.Count; } }
        public int AvailableCount { get { lock (_packages) return _packages.Count(p => !p.Consumed); } }

        public ValueTask<DeviceKeyPackage> PublishAsync(DeviceKeyPackage keyPackage, CancellationToken cancellationToken = default)
        {
            lock (_packages)
                _packages.Add(keyPackage);
            return ValueTask.FromResult(keyPackage);
        }

        public ValueTask<DeviceKeyPackage?> ConsumeOneAsync(TenantId tenantId, PrincipalId? ownerPrincipalId, AgentId? ownerAgentId, DeviceId? deviceId, CancellationToken cancellationToken = default)
        {
            lock (_packages)
            {
                var idx = _packages.FindIndex(p =>
                    p.TenantId == tenantId && !p.Consumed &&
                    (!ownerPrincipalId.HasValue || p.OwnerPrincipalId == ownerPrincipalId) &&
                    (!ownerAgentId.HasValue || p.OwnerAgentId == ownerAgentId) &&
                    (!deviceId.HasValue || p.DeviceId == deviceId));
                if (idx < 0)
                    return ValueTask.FromResult<DeviceKeyPackage?>(null);
                var consumed = _packages[idx] with { Consumed = true, ConsumedAt = DateTimeOffset.UtcNow };
                _packages[idx] = consumed;
                return ValueTask.FromResult<DeviceKeyPackage?>(consumed);
            }
        }
    }

    private sealed class InMemoryPushStore : IMessagingPushRegistrationStore
    {
        private readonly ConcurrentDictionary<(TenantId, DeviceId), PushRegistrationRecord> _items = new();
        public int Count => _items.Count;

        public ValueTask<PushRegistrationRecord> RegisterAsync(TenantId tenantId, string applicationId, PrincipalId principalId, DeviceId deviceId, PushProviderKind provider, string protectedTokenHandle, bool consentGranted, CancellationToken cancellationToken = default)
        {
            var rec = new PushRegistrationRecord(tenantId, applicationId, new PushRegistrationId(Ulid.NewUlid()), principalId, deviceId, provider, protectedTokenHandle, consentGranted, PushRegistrationStatus.Active, DateTimeOffset.UtcNow);
            _items[(tenantId, deviceId)] = rec;
            return ValueTask.FromResult(rec);
        }

        public ValueTask<bool> RevokeAsync(TenantId tenantId, PrincipalId principalId, DeviceId deviceId, PushProviderKind? provider = null, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(_items.TryRemove((tenantId, deviceId), out _));
    }
}
