using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OpenConnect.Abstractions;
using OpenConnect.Abstractions.Messaging;

namespace OpenConnect.Hosting.AspNetCore.Messaging;

internal static class MessagingRealtimeEventAuthorization
{
    internal static async Task<bool> IsAllowedAsync(IServiceScopeFactory scopes, MessagingActor actor,
        MessagingEventEnvelope envelope, CancellationToken cancellationToken)
    {
        if (envelope.TenantId != actor.TenantId || envelope.ConversationId is not { } conversation ||
            actor.PrincipalId is not { } principal || actor.DeviceId is null)
            return false;
        var isCall = envelope.Type is MessagingEventTypes.CallInvited or MessagingEventTypes.CallAccepted or
            MessagingEventTypes.CallDeclined or MessagingEventTypes.CallEnded or MessagingEventTypes.CallMissed;
        if (!isCall && envelope.Type is not (MessagingEventTypes.MessageCommitted or MessagingEventTypes.MessageDelivered or
            MessagingEventTypes.MessageRead or MessagingEventTypes.MembershipChanged or MessagingEventTypes.PresenceChanged or
            MessagingEventTypes.TypingChanged))
            return false;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var authorizer = scope.ServiceProvider.GetService<IMessagingAuthorizer>();
            if (authorizer is null || !(await authorizer.AuthorizeAsync(actor, MessagingPermission.Receive, conversation,
                cancellationToken: cancellationToken).ConfigureAwait(false)).Allowed)
                return false;
            if (!isCall)
                return true;
            using var document = JsonDocument.Parse(envelope.PayloadJson, new JsonDocumentOptions { MaxDepth = 16 });
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                document.RootElement.EnumerateObject().Count(item => item.NameEquals("callId")) != 1 ||
                !document.RootElement.TryGetProperty("callId", out var id) || id.ValueKind != JsonValueKind.String ||
                id.GetString() is not { } text || Ulid.Parse(text).ToString() != text)
                return false;
            var calls = scope.ServiceProvider.GetService<IMessagingCallStore>();
            if (calls is null)
                return false;
            var callId = new CallId(Ulid.Parse(text));
            var call = await calls.GetCallAsync(actor.TenantId, callId, cancellationToken).ConfigureAwait(false);
            return call is not null && call.TenantId == actor.TenantId && call.ApplicationId == actor.ApplicationId &&
                call.CallId == callId && call.ConversationId == conversation && (call.AllowedHumanRecipients.Contains(principal) ||
                    call.CallerKind == ParticipantKind.Human && call.CallerPrincipalId == principal) &&
                (await authorizer.AuthorizeAsync(actor, MessagingPermission.Receive, conversation,
                    cancellationToken: cancellationToken).ConfigureAwait(false)).Allowed;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) { return false; }
    }
}
