using System.Text;
using System.Text.Json;
using OpenConnect.Abstractions.Messaging;
using OpenConnect.Transport.Nats.Messaging;

namespace OpenConnect.Transport.Nats;

/// <summary>Validates and publishes committed worker or durable messaging envelopes with their stored message ID.</summary>
public sealed class CommittedEnvelopePublisher(IJetStreamPublisher broker)
{
    private static readonly HashSet<string> Forbidden = new(StringComparer.OrdinalIgnoreCase)
    {
        "plaintext", "body", "text", "messageText", "prompt", "accessToken", "refreshToken", "privateKey", "pushToken", "secret"
    };

    /// <summary>Publishes only a validated bounded envelope and awaits the broker acknowledgement.</summary>
    public async Task PublishAsync(string subject, string eventId, string payload, CancellationToken cancellationToken = default)
    {
        var bytes = Encoding.UTF8.GetBytes(payload ?? string.Empty);
        try
        {
            try
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(subject);
                ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
                ArgumentException.ThrowIfNullOrWhiteSpace(payload);
                if (bytes.Length > 64 * 1024)
                    throw new InvalidDataException("Outbox envelope exceeds the allowed size.");
                if (subject.StartsWith(MessagingNatsSubjects.DurableSubjectPrefix + ".", StringComparison.Ordinal))
                    ValidateMessaging(subject, eventId, bytes);
                else
                {
                    if (!IsWorkerSubject(subject))
                        throw new InvalidDataException("Unsupported outbox subject.");
                    var envelope = WorkerEnvelope.Parse(bytes);
                    if (!string.Equals(envelope.MessageId.ToString("D"), eventId, StringComparison.Ordinal))
                        throw new InvalidDataException("Outbox event identifier does not match its envelope.");
                }
            }
            catch (Exception exception) when (exception is InvalidDataException or JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException)
            {
                throw new CommittedEnvelopeValidationException("The committed outbox envelope is invalid.", exception);
            }
            await broker.PublishAsync(subject, bytes, eventId, cancellationToken).ConfigureAwait(false);
        }
        finally { Array.Clear(bytes); }
    }

    private static bool IsWorkerSubject(string subject) =>
        subject.StartsWith("oc.v1.", StringComparison.Ordinal) &&
        !subject.StartsWith("oc.v1.messaging.", StringComparison.Ordinal) &&
        subject.Split('.').All(token => token.Length > 0 && token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));

    private static void ValidateMessaging(string subject, string eventId, byte[] bytes)
    {
        MessagingNatsSubjects.ValidateSubject(subject);
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
        var root = document.RootElement;
        RejectUnsafe(root);
        var conversation = subject.Split('.')[^1];
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("schemaVersion", out var version) || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number) || number != 1 ||
            !root.TryGetProperty("eventId", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() != eventId ||
            !root.TryGetProperty("conversationId", out var conversationId) || conversationId.ValueKind != JsonValueKind.String || conversationId.GetString() != conversation ||
            !root.TryGetProperty("occurredAt", out var occurred) || occurred.ValueKind != JsonValueKind.String || !occurred.TryGetDateTimeOffset(out _) ||
            !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String ||
            type.GetString() is not (MessagingEventTypes.MessageCommitted or MessagingEventTypes.MembershipChanged or
                MessagingEventTypes.MessageDelivered or MessagingEventTypes.MessageRead or MessagingEventTypes.CallInvited or
                MessagingEventTypes.CallAccepted or MessagingEventTypes.CallDeclined or MessagingEventTypes.CallMissed or MessagingEventTypes.CallEnded))
            throw new InvalidDataException("Invalid messaging outbox envelope.");
        if (type.GetString() == MessagingEventTypes.MessageCommitted)
        {
            if (!HasFields(root, "schemaVersion", "eventId", "type", "conversationId", "sequence", "occurredAt", "payload") ||
                !root.TryGetProperty("sequence", out var sequence) || sequence.ValueKind != JsonValueKind.Number || !sequence.TryGetInt64(out var value) || value < 1 ||
                !root.TryGetProperty("payload", out var message) ||
                !HasFields(message, "messageId", "protocol", "epoch", "ciphertext", "nonce", "authTag", "payloadDigestSha256") ||
                !IsNonEmptyString(message, "messageId") || !IsNonEmptyString(message, "protocol") ||
                !message.TryGetProperty("epoch", out var epoch) || epoch.ValueKind != JsonValueKind.Number || !epoch.TryGetInt64(out var epochValue) || epochValue < 0 ||
                !IsBase64(message, "ciphertext") || !IsBase64(message, "nonce") || !IsBase64(message, "authTag") ||
                !message.TryGetProperty("payloadDigestSha256", out var digest) || digest.ValueKind != JsonValueKind.String ||
                digest.GetString() is not { Length: 64 } digestText || digestText.Any(c => !Uri.IsHexDigit(c)))
                throw new InvalidDataException("Invalid committed message envelope.");
        }
        else if (type.GetString() is MessagingEventTypes.MessageDelivered or MessagingEventTypes.MessageRead)
        {
            if (!HasFields(root, "schemaVersion", "eventId", "type", "conversationId", "messageId", "sequence", "principalId", "deviceId", "occurredAt") ||
                !IsCanonicalUlid(root, "messageId") || !IsCanonicalUlid(root, "principalId") || !IsCanonicalUlid(root, "deviceId") ||
                !root.TryGetProperty("sequence", out var sequence) || sequence.ValueKind != JsonValueKind.Number || !sequence.TryGetInt64(out var value) || value < 1 ||
                eventId != $"receipt-{root.GetProperty("messageId").GetString()}-{root.GetProperty("deviceId").GetString()}-{(type.GetString() == MessagingEventTypes.MessageRead ? "read" : "delivered")}")
                throw new InvalidDataException("Invalid receipt envelope.");
        }
        else if (type.GetString() is MessagingEventTypes.CallInvited or MessagingEventTypes.CallAccepted or
            MessagingEventTypes.CallDeclined or MessagingEventTypes.CallMissed or MessagingEventTypes.CallEnded)
        {
            if (!HasFields(root, "schemaVersion", "eventId", "type", "conversationId", "callId", "state", "occurredAt", "expiresAt", "mediaSecurityMode") ||
                !IsCanonicalUlid(root, "callId") || !IsNonEmptyString(root, "state") ||
                !root.TryGetProperty("expiresAt", out var expiry) || expiry.ValueKind != JsonValueKind.String || !expiry.TryGetDateTimeOffset(out _) ||
                !root.TryGetProperty("mediaSecurityMode", out var mode) || mode.ValueKind != JsonValueKind.String || mode.GetString() is not ("TransportOnly" or "EndpointE2EE") ||
                !ValidCallState(type.GetString()!, root.GetProperty("state").GetString()) ||
                !ValidCallEventId(eventId, root.GetProperty("callId").GetString()!))
                throw new InvalidDataException("Invalid call envelope.");
        }
        else if (!HasFields(root, "schemaVersion", "eventId", "type", "conversationId", "membershipVersion", "cryptoEpoch", "state", "occurredAt") ||
            !root.TryGetProperty("membershipVersion", out var membership) || membership.ValueKind != JsonValueKind.Number || !membership.TryGetInt64(out var membershipValue) || membershipValue < 0 ||
            !root.TryGetProperty("cryptoEpoch", out var crypto) || crypto.ValueKind != JsonValueKind.Number || !crypto.TryGetInt64(out var cryptoValue) || cryptoValue < 0 ||
            !IsNonEmptyString(root, "state"))
            throw new InvalidDataException("Invalid membership envelope.");
    }

    private static bool HasFields(JsonElement value, params string[] names) =>
        value.ValueKind == JsonValueKind.Object && value.EnumerateObject().Count() == names.Length &&
        names.All(name => value.TryGetProperty(name, out _));

    private static bool IsNonEmptyString(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(property.GetString());

    private static bool IsCanonicalUlid(JsonElement value, string name)
    {
        if (!value.TryGetProperty(name, out var property) || property.ValueKind != JsonValueKind.String)
            return false;
        var text = property.GetString();
        try
        { return text is not null && OpenConnect.Abstractions.Ulid.Parse(text).ToString() == text && text != "00000000000000000000000000"; }
        catch (Exception exception) when (exception is FormatException or ArgumentException) { return false; }
    }

    private static bool ValidCallState(string type, string? state) => type switch
    {
        MessagingEventTypes.CallInvited => state == "Invited",
        MessagingEventTypes.CallAccepted => state == "Accepted",
        MessagingEventTypes.CallDeclined => state == "Declined",
        MessagingEventTypes.CallMissed => state == "Missed",
        MessagingEventTypes.CallEnded => state is "Ended" or "Cancelled" or "Failed",
        _ => false
    };

    private static bool ValidCallEventId(string eventId, string callId)
    {
        var prefix = $"call-{callId}-v";
        if (!eventId.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        var version = eventId[prefix.Length..];
        return long.TryParse(version, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var value) &&
            value > 0 && value.ToString(System.Globalization.CultureInfo.InvariantCulture) == version;
    }

    private static bool IsBase64(JsonElement value, string name)
    {
        if (!IsNonEmptyString(value, name))
            return false;
        try
        { return Convert.FromBase64String(value.GetProperty(name).GetString()!).Length > 0; }
        catch (FormatException) { return false; }
    }

    private static void RejectUnsafe(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in value.EnumerateObject())
            {
                if (!seen.Add(property.Name) || Forbidden.Contains(property.Name))
                    throw new InvalidDataException("Outbox envelope contains unsafe or duplicate fields.");
                RejectUnsafe(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray())
                RejectUnsafe(item);
    }
}
