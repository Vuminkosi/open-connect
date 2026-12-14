# Requirements: re-validate session WebSocket authorization (#209, T2)

Problem: `SessionWebSocketHandler` authenticated and checked ownership once before `AcceptWebSocketAsync`. An expired token, revoked principal, or removed session kept receiving events.

| ID | Requirement |
| --- | --- |
| AC1 | When the authenticated principal's expiry (`AuthenticationProperties.ExpiresUtc`, else `exp` claim) passes, the socket closes within the poll period (about 50 ms) with status 1008 and reason `authentication expired`. No event is sent afterwards. |
| AC2 | An optional host-registered `ISessionStreamAuthorizationValidator` runs at the recheck interval. `false` closes with 1008 `authorization revoked`. Absent validator keeps prior behavior apart from expiry. |
| AC3 | At the same interval the session is re-read; missing or tenant/principal mismatch closes with 1008 `authorization revoked`. |
| AC4 | Tests cover expiry mid-stream, revocation mid-stream, session removal, validator exception, and an unaffected valid connection. |
| AC5 | README documents close statuses, interval, hook, and reconnect with `afterSequence`. |

Security: fail closed; validator exceptions close with 1011 `authorization check failed`; logs contain only the exception type; close reasons are fixed strings; no token contents anywhere.
Compatibility: public API only adds one interface; defaults (no expiry, no hook) keep existing behavior; `SessionWebSocketOptions` stays internal.
Rollback: revert the commit; no data or schema changes.
