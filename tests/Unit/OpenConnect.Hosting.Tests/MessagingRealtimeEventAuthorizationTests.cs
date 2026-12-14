using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Hosting.AspNetCore.Messaging;
using Xunit;

namespace OpenConnect.Hosting.AspNetCore.Tests;

public sealed class MessagingRealtimeEventAuthorizationTests
{
    [Fact]
    public async Task DeliveryRequiresCurrentMembershipAndRestrictedCallAudience()
    {
        var tenant = new TenantId(Ulid.NewUlid());
        var conversation = new ConversationId(Ulid.NewUlid());
        var caller = new PrincipalId(Ulid.NewUlid());
        var recipient = new PrincipalId(Ulid.NewUlid());
        var outsider = new PrincipalId(Ulid.NewUlid());
        var device = new DeviceId(Ulid.NewUlid());
        var callId = new CallId(Ulid.NewUlid());
        var now = DateTimeOffset.UtcNow;
        var call = new MessagingCallRecord(tenant, "app", callId, conversation, ParticipantKind.Human, caller, null,
            [recipient], CallState.Invited, CallMediaSecurityMode.EndpointE2EE, now, now.AddMinutes(1));
        var authorizer = new TestAuthorizer();
        var calls = new TestCallStore(call);
        using var provider = new ServiceCollection().AddSingleton<IMessagingAuthorizer>(authorizer)
            .AddSingleton<IMessagingCallStore>(calls).BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        var envelope = new MessagingEventEnvelope(1, "event", MessagingEventTypes.CallInvited, tenant, conversation, 1,
            "", now, $"{{\"callId\":\"{callId.Value}\"}}");
        MessagingActor Actor(PrincipalId id) => new(tenant, "app", ParticipantKind.Human, id, null, device);
        Assert.True(await MessagingRealtimeEventAuthorization.IsAllowedAsync(scopes, Actor(caller), envelope, default));
        Assert.True(await MessagingRealtimeEventAuthorization.IsAllowedAsync(scopes, Actor(recipient), envelope, default));
        Assert.False(await MessagingRealtimeEventAuthorization.IsAllowedAsync(scopes, Actor(outsider), envelope, default));
        Assert.False(await MessagingRealtimeEventAuthorization.IsAllowedAsync(scopes, Actor(caller) with { ApplicationId = "other" }, envelope, default));
        Assert.False(await MessagingRealtimeEventAuthorization.IsAllowedAsync(scopes, Actor(caller), envelope with { PayloadJson = "{}" }, default));
        Assert.False(await MessagingRealtimeEventAuthorization.IsAllowedAsync(scopes, Actor(caller), envelope with { TenantId = new TenantId(Ulid.NewUlid()) }, default));
        calls.ReturnedCall = call with { CallId = new CallId(Ulid.NewUlid()) };
        Assert.False(await MessagingRealtimeEventAuthorization.IsAllowedAsync(scopes, Actor(caller), envelope, default));
        calls.ReturnedCall = call;
        calls.OnRead = () => authorizer.Allowed = false;
        Assert.False(await MessagingRealtimeEventAuthorization.IsAllowedAsync(scopes, Actor(caller), envelope, default));
        calls.OnRead = null;
        authorizer.Allowed = false;
        Assert.False(await MessagingRealtimeEventAuthorization.IsAllowedAsync(scopes, Actor(caller), envelope, default));
    }

    private sealed class TestAuthorizer : IMessagingAuthorizer
    {
        internal bool Allowed { get; set; } = true;
        public ValueTask<MessagingAuthorizationDecision> AuthorizeAsync(MessagingActor actor, MessagingPermission permission,
            ConversationId? conversationId = null, MessagingActor? target = null, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(new MessagingAuthorizationDecision(Allowed));
    }

    private sealed class TestCallStore(MessagingCallRecord call) : IMessagingCallStore
    {
        private readonly CallId _id = call.CallId;
        internal MessagingCallRecord ReturnedCall { get; set; } = call;
        internal Action? OnRead { get; set; }
        public ValueTask<MessagingCallRecord?> GetCallAsync(TenantId tenantId, CallId callId, CancellationToken cancellationToken = default)
        {
            OnRead?.Invoke();
            return ValueTask.FromResult<MessagingCallRecord?>(callId == _id ? ReturnedCall : null);
        }
        public ValueTask<MessagingCallRecord> CreateCallAsync(MessagingCallRecord value, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<IReadOnlyList<MessagingCallRecord>> GetActiveCallsForConversationAsync(TenantId tenantId, ConversationId conversationId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask<bool> TryTransitionCallAsync(MessagingCallRecord updated, CallState expectedState, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
