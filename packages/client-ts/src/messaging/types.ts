export type ConversationSecurityProfile =
  | "private-e2ee"
  | "agent-e2ee"
  | "governed";

export type ConversationState = "active" | "closed" | "archived";

export type ParticipantKind = "human" | "agent";

export type ParticipantRole = "owner" | "member" | "guest" | "operational-agent";

export type ParticipantStatus = "active" | "left" | "removed" | "revoked";

export type MessageReceiptKind =
  | "queued"
  | "committed"
  | "delivered"
  | "read"
  | "failed";

export type MessagingConnectionState =
  | "disconnected"
  | "connecting"
  | "connected"
  | "reconnecting"
  | "offline"
  | "revoked"
  | "error";

export type CallMediaSecurityMode = "transport-only" | "endpoint-e2ee";

export type CallState =
  | "invited"
  | "ringing"
  | "accepted"
  | "connecting"
  | "connected"
  | "ended"
  | "declined"
  | "missed"
  | "cancelled"
  | "failed";

export type DevicePlatform =
  | "web"
  | "desktop"
  | "android"
  | "ios"
  | "agent-endpoint"
  | "other";

export type DeviceStatus = "pending-verification" | "verified" | "revoked";

export type EnrollmentState =
  | "pending"
  | "claimed"
  | "approved"
  | "consumed"
  | "expired"
  | "cancelled"
  | "denied";

export type PushProviderKind = "fcm" | "web-push";

export type PushRegistrationStatus = "active" | "invalid-token" | "revoked";

export interface AgentId {
  readonly value: string;
}

export interface MessagingProfileIdentity {
  readonly profileId: string;
  readonly baseGatewayUrl: string;
  readonly tenantId: string;
  readonly applicationId: string;
  readonly issuer: string;
  readonly subject: string;
  readonly deviceId: string;
}

export interface MessagingCompatibilityInfo {
  readonly contractVersion: string;
  readonly issuer: string;
  readonly applicationId: string;
  readonly companyDisplayName: string;
  readonly applicationDisplayName: string;
  readonly requireEncryption: boolean;
  readonly allowUnencryptedFallback: boolean;
  readonly capabilities: readonly string[];
  readonly supportedSecurityProfiles: readonly ConversationSecurityProfile[];
}

export interface MessagingListResponse<T> {
  readonly items: readonly T[];
}

export interface MessagingPagedListResponse<T> {
  readonly items: readonly T[];
  readonly total: number;
  readonly limit: number;
  readonly offset: number;
}

export interface MessagingActor {
  readonly tenantId: string;
  readonly applicationId: string;
  readonly kind: ParticipantKind;
  readonly principalId?: string | null;
  readonly agentId?: AgentId | null;
  readonly deviceId?: string | null;
  readonly issuer?: string | null;
  readonly subject?: string | null;
}

export interface CreateMessagingConversationRequest {
  readonly securityProfile: ConversationSecurityProfile;
  readonly initialParticipants: readonly MessagingActor[];
}

export interface OperationalAgentDiscoveryItem {
  readonly agentId: AgentId;
  readonly displayName: string;
  readonly description: string;
  readonly avatarUrl?: string | null;
  readonly allowedCapabilities: readonly string[];
  readonly isReady: boolean;
}

export interface EncryptedMessageEnvelope {
  readonly protocol: string;
  readonly cryptoEpoch: number;
  readonly ciphertextBase64: string;
  readonly nonceBase64: string;
  readonly authTagBase64: string;
  readonly associatedDataBase64?: string;
  readonly senderKeyId?: string;
}

export interface MessageRecord {
  readonly tenantId: string;
  readonly conversationId: string;
  readonly messageId: string;
  readonly sequence: number;
  readonly senderKind: ParticipantKind;
  readonly senderPrincipalId?: string | null;
  readonly senderAgentId?: AgentId | null;
  readonly senderDeviceId?: string | null;
  readonly envelope: EncryptedMessageEnvelope;
  readonly clientOperationId: string;
  readonly payloadDigestSha256: string;
  readonly createdAt: string;
  readonly correlationId?: string | null;
}

export interface MessagingMessagePageResponse {
  readonly items: readonly MessageRecord[];
  readonly nextCursor?: string | null;
  readonly hasMore: boolean;
}

export interface RecordMessageReceiptRequest {
  readonly conversationId: string;
  readonly kind: MessageReceiptKind;
  readonly failureReason?: string | null;
}

export interface MessagingCallRecord {
  readonly tenantId: string;
  readonly applicationId: string;
  readonly callId: string;
  readonly conversationId: string;
  readonly callerKind: ParticipantKind;
  readonly callerPrincipalId?: string | null;
  readonly callerAgentId?: AgentId | null;
  readonly allowedHumanRecipients: readonly string[];
  readonly state: CallState;
  readonly mediaSecurityMode: CallMediaSecurityMode;
  readonly createdAt: string;
  readonly expiresAt: string;
  readonly acceptedDeviceId?: string | null;
  readonly acceptedPrincipalId?: string | null;
  readonly voiceSessionId?: string | null;
  readonly admissionTokenHash?: string | null;
  readonly endedAt?: string | null;
  readonly endReason?: string | null;
}

export interface AcceptMessagingCallResponse {
  readonly call: MessagingCallRecord;
  readonly voiceSessionId: string;
  readonly admissionToken: string;
  readonly admissionExpiresAt: string;
}

export interface DeviceEnrollmentQrPayload {
  readonly version: number;
  readonly type: string;
  readonly baseGatewayUrl: string;
  readonly tenantId: string;
  readonly applicationId: string;
  readonly pairingId: string;
  readonly enrollmentToken: string;
  readonly expiresAt: string;
}

export interface DeviceEnrollmentRecord {
  readonly tenantId: string;
  readonly applicationId: string;
  readonly enrollmentId: string;
  readonly initiatingPrincipalId: string;
  readonly issuer: string;
  readonly subject: string;
  readonly tokenHashSha256: string;
  readonly verificationCode: string;
  readonly state: EnrollmentState;
  readonly createdAt: string;
  readonly expiresAt: string;
  readonly claimedDeviceId?: string | null;
  readonly claimedDevicePublicKeyBase64?: string | null;
  readonly claimedDeviceName?: string | null;
  readonly claimedPlatform?: DevicePlatform | null;
  readonly challengeNonceBase64?: string | null;
  readonly claimedAt?: string | null;
  readonly approvedAt?: string | null;
  readonly consumedAt?: string | null;
}

export interface DeviceEnrollmentCreationResult {
  readonly record: DeviceEnrollmentRecord;
  readonly plaintextEnrollmentToken: string;
  readonly qrPayload: DeviceEnrollmentQrPayload;
}

export interface CompleteEnrollmentRequest {
  readonly tenantId: string;
  readonly deviceId: string;
  readonly completionProofSignatureBase64: string;
  readonly audience?: string | null;
}

export interface RegisterPushRequest {
  readonly provider: PushProviderKind;
  readonly protectedTokenHandle: string;
  readonly consentGranted: boolean;
}

export interface MessagingEventEnvelope {
  readonly schemaVersion: number;
  readonly eventId: string;
  readonly type: string;
  readonly tenantId: string;
  readonly conversationId?: string;
  readonly sequence: number;
  readonly cursor: string;
  readonly occurredAt: string;
  readonly payloadJson: string;
  readonly correlationId?: string;
}

export interface MessagingEventReplayResponse {
  readonly events: readonly MessagingEventEnvelope[];
  readonly nextCursor?: string;
  readonly hasMore: boolean;
}
