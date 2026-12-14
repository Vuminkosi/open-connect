/**
 * Versioned OpenConnect v1 shared types.
 * Mirrors contracts/openapi/openconnect.v1.yaml (read-only) and the
 * contracts/jsonschema descriptors. Error codes use snake_case; task states /
 * capability kinds / states use the exact contract spellings.
 */

/** Wire schema version for versioned OpenConnect descriptors and events. */
export const OPENCONNECT_SCHEMA_VERSION = "openconnect.v1" as const;
export type OpenConnectSchemaVersion = typeof OPENCONNECT_SCHEMA_VERSION;

/**
 * snake_case stable error codes (see repo AGENTS.md error handling).
 * Consumers with exhaustive switches should include a default branch as new codes may be added.
 */
export type OpenConnectErrorCode =
  | "task_not_found"
  | "session_not_found"
  | "unauthorized"
  | "forbidden"
  | "tool_not_allowed"
  | "approval_required"
  | "capability_unavailable"
  | "privacy_blocked"
  | "invalid_request"
  | "conflict"
  | "rate_limited"
  | "legacy_event_without_identity"
  | "unprocessable_entity"
  | "request_aborted"
  | "request_timeout"
  | "stream_closed";

/** Per-request options supported by HTTP methods. */
export interface RequestOptions {
  signal?: AbortSignal;
}

/** Task lifecycle states per POST /tasks 202 response. */
export type TaskState =
  | "accepted"
  | "preparing"
  | "running"
  | "awaiting-user"
  | "awaiting-approval"
  | "paused"
  | "completed"
  | "failed"
  | "cancel-requested"
  | "cancelled"
  | "outcome-unknown";

/** Capability kinds per contracts/jsonschema/capability.json. */
export type CapabilityKind =
  | "chat"
  | "embedding"
  | "image"
  | "audio"
  | "classification"
  | "security-scan"
  | "tool";

/** Capability states per contracts/jsonschema/capability.json. */
export type CapabilityState =
  | "disabled"
  | "loading"
  | "ready"
  | "degraded"
  | "failed";

/** Ready host registry descriptor returned by GET /capabilities/ready. */
export interface ReadyHostCapability {
  id: { value: string };
  kind: "security" | "model" | "tool" | "transport";
  state: "ready";
}

export interface CreateTaskRequest {
  clientTaskId: string;
  message?: string | null;
  sessionId?: string | null;
}

export interface TaskRecord {
  id: string;
  tenantId: string;
  principalId: string;
  state: TaskState;
}

export interface Capability {
  schemaVersion: OpenConnectSchemaVersion;
  id: string;
  kind: CapabilityKind;
  state: CapabilityState;
  version: string;
  localOnly?: boolean;
}

export interface SessionEvent {
  schemaVersion: OpenConnectSchemaVersion;
  eventId: string;
  /** Dotted event name, e.g. "task.completed". */
  eventType: string;
  sessionId: string;
  sequence: number;
  occurredAt: string;
  correlationId?: string | null;
  payload: Record<string, unknown>;
}

/** Server `registered` control frame sent once after a session event stream connects. */
export interface SessionRegistration {
  connectionId: string;
  sessionId: string;
}

/** WebSocket close metadata passed to `subscribeEvents` `onClose` handlers. */
export interface SessionCloseEvent {
  code: number;
  reason: string;
  wasClean: boolean;
}

/** Short-lived single-use ticket returned by POST /sessions/{id}/events/ticket. */
export interface SessionEventTicket {
  ticket: string;
  expiresAt: string;
}

export interface ErrorBody {
  /** snake_case machine-readable code. */
  code: OpenConnectErrorCode;
  message: string;
  correlationId?: string;
}
