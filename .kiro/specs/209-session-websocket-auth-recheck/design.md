# Design

- `ResolveAuthenticationDeadlineAsync`: `HttpContext.AuthenticateAsync()` (default scheme) `ExpiresUtc`, falling back to the `exp` claim; `null` means no deadline. Resolved before the upgrade.
- `SessionWebSocketOptions.AuthorizationRecheckInterval` (internal, default 5 s, floor 100 ms).
- Local `RevokedAsync` in `HandleAsync`: checks the deadline on every call, and ownership plus validator when the interval elapsed. On a violation it calls `CloseOutputAsync` (5 s timeout) and the caller returns. Called at loop start and before every `SendRecordAsync`, in both replay and live phases, so no event follows expiry.
- Existing `using var connection` disposal releases the bound connection and pending interactions on every return path.
- `TimeProvider` from DI is honored, defaulting to system time.
