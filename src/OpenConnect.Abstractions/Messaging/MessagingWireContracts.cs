using System.Text.Json;
using System.Text.Json.Serialization;
using OpenConnect.Abstractions.Serialization;

namespace OpenConnect.Abstractions.Messaging;

/// <summary>Creates JSON serializer options shared by the OpenConnect IMessaging host and .NET client SDK.</summary>
public static class OpenConnectMessagingJson
{
    /// <summary>Creates serializer options that serialize all OpenConnect core and messaging ULID identifiers as canonical JSON strings.</summary>
    public static JsonSerializerOptions CreateOptions(JsonSerializerDefaults defaults = JsonSerializerDefaults.Web)
    {
        var options = OpenConnectHttpJson.CreateOptions(defaults);
        options.Converters.Add(new MessagingUlidIdentifierJsonConverterFactory());
        return options;
    }

    private sealed class MessagingUlidIdentifierJsonConverterFactory : JsonConverterFactory
    {
        public override bool CanConvert(Type typeToConvert) =>
            typeToConvert == typeof(ConversationId)
            || typeToConvert == typeof(MessageId)
            || typeToConvert == typeof(DeviceId)
            || typeToConvert == typeof(CallId)
            || typeToConvert == typeof(EnrollmentId)
            || typeToConvert == typeof(FollowUpId)
            || typeToConvert == typeof(ContinuationId)
            || typeToConvert == typeof(AttachmentId)
            || typeToConvert == typeof(KeyPackageId)
            || typeToConvert == typeof(RefreshGrantId)
            || typeToConvert == typeof(PushRegistrationId)
            || typeToConvert == typeof(ApprovalRequestId);

        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
            (JsonConverter)Activator.CreateInstance(typeof(IdentifierConverter<>).MakeGenericType(typeToConvert))!;

        private sealed class IdentifierConverter<TIdentifier> : JsonConverter<TIdentifier>
        {
            private static readonly UlidJsonConverter Inner = new();

            public override TIdentifier Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                var ulid = Inner.Read(ref reader, typeof(Ulid), options);
                return (TIdentifier)Activator.CreateInstance(typeof(TIdentifier), ulid)!;
            }

            public override void Write(Utf8JsonWriter writer, TIdentifier value, JsonSerializerOptions options)
            {
                var ulid = (Ulid)typeof(TIdentifier).GetProperty("Value")!.GetValue(value)!;
                Inner.Write(writer, ulid, options);
            }
        }
    }
}

/// <summary>
/// Safe pre-enrollment compatibility metadata returned by <c>GET /openconnect/v1/messaging/compatibility</c>.
/// Intentionally omits tenant identifiers, tenant membership, and operational agent lists.
/// </summary>
public sealed record MessagingCompatibilityInfo(
    string ContractVersion,
    string Issuer,
    string ApplicationId,
    string CompanyDisplayName,
    string ApplicationDisplayName,
    bool RequireEncryption,
    bool AllowUnencryptedFallback,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<ConversationSecurityProfile> SupportedSecurityProfiles);

/// <summary>Standard list envelope returned by messaging collection endpoints.</summary>
public sealed record MessagingListResponse<T>(IReadOnlyList<T> Items);

/// <summary>Standard offset-paginated list envelope returned by discovery endpoints.</summary>
public sealed record MessagingPagedListResponse<T>(
    IReadOnlyList<T> Items,
    int Total,
    int Limit,
    int Offset);

/// <summary>Cursor-paginated message history envelope returned by <c>GET /openconnect/v1/messaging/conversations/{id}/messages</c>.</summary>
public sealed record MessagingMessagePageResponse(
    IReadOnlyList<MessageRecord> Items,
    string? NextCursor,
    bool HasMore);

/// <summary>Response envelope for cursor-paginated event replay.</summary>
public sealed record MessagingEventReplayResponse(
    IReadOnlyList<MessagingEventEnvelope> Events,
    string? NextCursor,
    bool HasMore);

/// <summary>Request payload for creating a human-inclusive conversation.</summary>
public sealed record CreateMessagingConversationRequest(
    ConversationSecurityProfile SecurityProfile,
    IReadOnlyList<MessagingActor> InitialParticipants);

/// <summary>Request payload for adding a participant to a conversation.</summary>
public sealed record AddMessagingParticipantRequest(
    ParticipantKind Kind,
    ParticipantRole Role,
    PrincipalId? PrincipalId = null,
    AgentId? AgentId = null);

/// <summary>Request payload for sending an encrypted message envelope.</summary>
public sealed record SendEncryptedMessageRequest(
    EncryptedMessageEnvelope Envelope,
    string ClientOperationId,
    string? CorrelationId = null);

/// <summary>Request payload for recording a monotonic delivery or read receipt.</summary>
public sealed record RecordMessageReceiptRequest(
    ConversationId ConversationId,
    MessageReceiptKind Kind,
    string? FailureReason = null);

/// <summary>Request payload for creating a voice/media call invitation.</summary>
public sealed record CreateMessagingCallRequest(
    ConversationId ConversationId,
    CallMediaSecurityMode MediaSecurityMode = CallMediaSecurityMode.EndpointE2EE,
    bool RequireEncryption = true,
    int? RingTimeoutSeconds = null);

/// <summary>Response envelope returned when a human device accepts a messaging call.</summary>
public sealed record AcceptMessagingCallResponse(
    MessagingCallRecord Call,
    SessionId VoiceSessionId,
    string AdmissionToken,
    DateTimeOffset AdmissionExpiresAt);

/// <summary>Optional reason payload for declining or ending a call.</summary>
public sealed record MessagingCallReasonRequest(string? Reason = null);

/// <summary>Optional request payload for initiating a device enrollment pairing.</summary>
public sealed record InitiateEnrollmentRequest(
    string? BaseGatewayUrl = null,
    int? ExpirySeconds = null);

/// <summary>Request payload for redeeming a scanned QR enrollment token on mobile.</summary>
public sealed record RedeemEnrollmentRequest(
    string EnrollmentToken,
    DeviceId DeviceId,
    string DevicePublicKeyBase64,
    string DeviceDisplayName,
    DevicePlatform Platform,
    string ChallengeProofSignatureBase64);

/// <summary>Optional request payload for approving or denying a claimed device enrollment.</summary>
public sealed record ConfirmEnrollmentRequest(bool Deny = false);

/// <summary>Request payload for completing an approved device enrollment.</summary>
public sealed record CompleteEnrollmentRequest(
    TenantId TenantId,
    DeviceId DeviceId,
    string CompletionProofSignatureBase64,
    string? Audience = null);

/// <summary>Request payload for rotating a device-scoped refresh token.</summary>
public sealed record RefreshMobileTokenRequest(
    string RefreshToken,
    DeviceId DeviceId);

/// <summary>Request payload for registering a protected push notification token handle.</summary>
public sealed record RegisterPushRequest(
    PushProviderKind Provider,
    string ProtectedTokenHandle,
    bool ConsentGranted);

/// <summary>Request payload for publishing a single-use device key package.</summary>
public sealed record PublishKeyPackageRequest(
    string Protocol,
    string PublicPackageBase64,
    DeviceId? DeviceId = null,
    DateTimeOffset? ExpiresAt = null);

/// <summary>Request payload for reserving an encrypted attachment upload.</summary>
public sealed record InitAttachmentRequest(
    ConversationId ConversationId,
    long EncryptedSizeBytes,
    string EncryptedDigestSha256);

/// <summary>Request payload for completing a reserved encrypted attachment upload.</summary>
public sealed record CompleteAttachmentRequest(
    AttachmentId AttachmentId,
    string EncryptedPayloadBase64);

/// <summary>Request payload for scheduling a durable operational follow-up.</summary>
public sealed record ScheduleFollowUpRequest(
    ConversationId ConversationId,
    PrincipalId RecipientPrincipalId,
    AgentId AgentId,
    DateTimeOffset DueAtUtc,
    int MaxAttempts,
    string IdempotencyKey,
    string CausalEventId,
    TaskId? TaskId = null,
    TimeOnly? QuietHoursStartUtc = null,
    TimeOnly? QuietHoursEndUtc = null);

/// <summary>Response envelope returned when issuing a single-use WebSocket ticket.</summary>
public sealed record MessagingWebSocketTicketResponse(
    string Ticket,
    DateTimeOffset ExpiresAt);
