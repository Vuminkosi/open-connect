import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { describe, expect, it, vi } from "vitest";
import {
  BROWSER_CRYPTO_PROTOCOL,
  MessagingQrValidationError,
  MessagingRealtimeClient,
  decryptMessageEnvelope,
  deriveEpochAesGcmKey,
  encryptMessageEnvelope,
  generateBrowserDeviceKeyPair,
  parseAndValidateEnrollmentQr,
  subscribeWebPush,
  type AcceptMessagingCallResponse,
  type CompleteEnrollmentRequest,
  type CreateMessagingConversationRequest,
  type MessagingCompatibilityInfo,
  type MessagingEventEnvelope,
  type MessagingMessagePageResponse,
  type MessagingPagedListResponse,
  type MessagingWebSocketLike,
  type OperationalAgentDiscoveryItem,
  type RecordMessageReceiptRequest,
  type RegisterPushRequest,
} from "../src/index.js";

describe("OpenConnect IMessaging browser SDK", () => {
  it("validates a well-formed HTTPS QR enrollment payload", () => {
    const now = new Date("2026-11-25T12:00:00Z");
    const raw = JSON.stringify({
      version: 1,
      type: "openconnect.device.enrollment",
      baseGatewayUrl: "https://gateway.company.example/app",
      tenantId: "01J00000000000000000000001",
      applicationId: "insurance-crm",
      pairingId: "01J00000000000000000000002",
      enrollmentToken: "high-entropy-single-use-token-0123456789",
      expiresAt: "2026-11-25T12:02:00Z",
    });

    const parsed = parseAndValidateEnrollmentQr(raw, { now });
    expect(parsed.baseGatewayUrl).toBe("https://gateway.company.example/app/");
    expect(parsed.applicationId).toBe("insurance-crm");
  });

  it("rejects insecure HTTP, embedded credentials, fragments, and expired QR payloads", () => {
    const now = new Date("2026-11-25T12:00:00Z");
    const base = {
      version: 1,
      type: "openconnect.device.enrollment",
      baseGatewayUrl: "https://gateway.company.example/",
      tenantId: "tenant-1",
      applicationId: "app-1",
      pairingId: "pair-1",
      enrollmentToken: "high-entropy-single-use-token-0123456789",
      expiresAt: "2026-11-25T12:05:00Z",
    };

    expect(() =>
      parseAndValidateEnrollmentQr(
        JSON.stringify({ ...base, baseGatewayUrl: "http://gateway.company.example/" }),
        { now }
      )
    ).toThrow(MessagingQrValidationError);

    expect(() =>
      parseAndValidateEnrollmentQr(
        JSON.stringify({ ...base, baseGatewayUrl: "https://user:pass@gateway.company.example/" }),
        { now }
      )
    ).toThrow(MessagingQrValidationError);

    expect(() =>
      parseAndValidateEnrollmentQr(
        JSON.stringify({ ...base, baseGatewayUrl: "https://gateway.company.example/#frag" }),
        { now }
      )
    ).toThrow(MessagingQrValidationError);

    expect(() =>
      parseAndValidateEnrollmentQr(
        JSON.stringify({ ...base, expiresAt: "2026-11-25T11:59:59Z" }),
        { now }
      )
    ).toThrow(MessagingQrValidationError);
  });

  it("encrypts and decrypts via WebCrypto ECDH + AES-256-GCM and rejects tampered ciphertext", async () => {
    const alice = await generateBrowserDeviceKeyPair();
    const bob = await generateBrowserDeviceKeyPair();

    const aliceKey = await deriveEpochAesGcmKey(
      alice.keyPair.privateKey,
      bob.publicKeySpkiBase64,
      "conv-1",
      3
    );
    const bobKey = await deriveEpochAesGcmKey(
      bob.keyPair.privateKey,
      alice.publicKeySpkiBase64,
      "conv-1",
      3
    );

    const envelope = await encryptMessageEnvelope(
      aliceKey,
      "Claim #4821 approved for settlement",
      3,
      "tenant-1:conv-1:3"
    );
    expect(envelope.protocol).toBe(BROWSER_CRYPTO_PROTOCOL);

    const decrypted = await decryptMessageEnvelope(bobKey, envelope, "tenant-1:conv-1:3");
    expect(decrypted).toBe("Claim #4821 approved for settlement");

    // Wrong AAD must fail authentication.
    await expect(
      decryptMessageEnvelope(bobKey, envelope, "tenant-2:conv-1:3")
    ).rejects.toThrow();
  });

  it("fences realtime events by profile epoch, deduplicates event IDs, and replays from cursor", async () => {
    let activeEpoch = 1;
    let fakeSocket: MessagingWebSocketLike | null = null;
    const received: MessagingEventEnvelope[] = [];

    const replayEvent: MessagingEventEnvelope = {
      schemaVersion: 1,
      eventId: "evt-1",
      type: "messaging.message.committed",
      tenantId: "t1",
      conversationId: "c1",
      sequence: 1,
      cursor: "cur-1",
      occurredAt: "2026-11-25T12:00:00Z",
      payloadJson: "{}",
    };

    const client = new MessagingRealtimeClient({
      webSocketUrl: "wss://gateway.company.example/openconnect/v1/messaging/realtime",
      profileId: "prof-a",
      profileEpoch: 1,
      isCurrentEpoch: (epoch, id) => epoch === activeEpoch && id === "prof-a",
      createWebSocket: () => {
        fakeSocket = {
          onopen: null,
          onmessage: null,
          onerror: null,
          onclose: null,
          close: vi.fn(),
        };
        return fakeSocket;
      },
      replaySinceCursor: async () => ({
        events: [replayEvent],
        nextCursor: "cur-1",
        hasMore: false,
      }),
      onEvent: (ev) => received.push(ev),
    });

    await client.connect();
    fakeSocket!.onopen?.({});
    await vi.waitFor(() => expect(received).toHaveLength(1));
    expect(client.currentCursor).toBe("cur-1");

    // Duplicate event ID must be deduplicated.
    fakeSocket!.onmessage?.({ data: JSON.stringify(replayEvent) });
    expect(received).toHaveLength(1);

    // Late callback after profile switch (epoch incremented) must be dropped.
    activeEpoch = 2;
    fakeSocket!.onmessage?.({
      data: JSON.stringify({ ...replayEvent, eventId: "evt-2", sequence: 2, cursor: "cur-2" }),
    });
    expect(received).toHaveLength(1);
    client.dispose();
  });

  it("gates Web Push subscription behind explicit consent", async () => {
    await expect(
      subscribeWebPush({
        vapidPublicKeyBase64Url: "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8U",
        consentGranted: false,
      })
    ).rejects.toThrow("Explicit user consent");

    const result = await subscribeWebPush({
      vapidPublicKeyBase64Url: "BEl62iUYgUivxIkv69yViEuiBIa-Ib9-SkvMeAtA3LFgDzkrxZJjSgSnfckjBJuBkr3qBUYIHBQFLXYp5Nksh8U",
      consentGranted: true,
      pushManager: {
        subscribe: async () => ({
          endpoint: "https://push.example/sub/123",
          toJSON: () => ({ keys: { p256dh: "p256dh-key", auth: "auth-key" } }),
        }),
      },
    });
    expect(result.endpoint).toBe("https://push.example/sub/123");
    expect(result.consentGranted).toBe(true);
  });

  it("matches shared JSON wire contract fixtures across .NET and TypeScript", () => {
    const fixtureDir = resolve(__dirname, "../../../contracts/fixtures/imessaging");
    const loadJson = <T>(name: string): T =>
      JSON.parse(readFileSync(resolve(fixtureDir, name), "utf8")) as T;

    const compat = loadJson<MessagingCompatibilityInfo>("compatibility-response-valid.json");
    expect(compat.contractVersion).toBe("openconnect.messaging.v1");
    expect(compat.applicationDisplayName).toBe("Claims Workspace");
    expect(compat.capabilities).toContain("messaging.inapp.send");
    expect("tenantId" in compat).toBe(false);

    const createConv = loadJson<CreateMessagingConversationRequest>("create-conversation-request-valid.json");
    expect(createConv.securityProfile).toBe("agent-e2ee");
    expect(createConv.initialParticipants).toHaveLength(1);
    expect(createConv.initialParticipants[0]?.agentId?.value).toBe("claims-triage-agent");

    const discover = loadJson<MessagingPagedListResponse<OperationalAgentDiscoveryItem>>("discover-agents-response-valid.json");
    expect(discover.total).toBe(1);
    expect(discover.items[0]?.agentId.value).toBe("claims-triage-agent");

    const messages = loadJson<MessagingMessagePageResponse>("list-messages-response-valid.json");
    expect(messages.items).toHaveLength(1);
    expect(messages.nextCursor).toBe("opaque-cursor-v1");
    expect(messages.hasMore).toBe(false);

    const receipt = loadJson<RecordMessageReceiptRequest>("record-receipt-request-valid.json");
    expect(receipt.conversationId).toBe("01J00000000000000000000010");
    expect(receipt.kind).toBe("delivered");

    const acceptCall = loadJson<AcceptMessagingCallResponse>("accept-call-response-valid.json");
    expect(acceptCall.call.state).toBe("accepted");
    expect(acceptCall.voiceSessionId).toBe("01J00000000000000000000040");
    expect(acceptCall.admissionToken).toBe("short-lived-admission-token");

    const completeEnroll = loadJson<CompleteEnrollmentRequest>("complete-enrollment-request-valid.json");
    expect(completeEnroll.tenantId).toBe("01J00000000000000000000001");
    expect(completeEnroll.deviceId).toBe("01J00000000000000000000003");
    expect(completeEnroll.completionProofSignatureBase64).toBeTruthy();

    const pushReq = loadJson<RegisterPushRequest>("register-push-request-valid.json");
    expect(pushReq.provider).toBe("fcm");
    expect(pushReq.protectedTokenHandle).toBe("protected-handle-opaque-v1");
    expect(pushReq.consentGranted).toBe(true);
  });
});
