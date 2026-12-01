# Inference worker

`POST /internal/v1/execute` supports an optional `idempotencyKey`. Reusing a key
with the same normalized input replays the original response for 15 minutes;
`requestId` may change between retries and is not part of the input fingerprint.
Reusing a key with different input returns HTTP 409 with
`{"detail":"idempotency_conflict"}`. Concurrent identical requests share one
execution, and failed executions are not cached.
