# Inference worker

`POST /internal/v1/execute` supports an optional `idempotencyKey`. Reusing a key
with the same normalized input replays a cached response for up to 15 minutes;
`requestId` may change between retries and is not part of the input fingerprint.
Reusing a key with different input returns HTTP 409 with
`{"detail":"idempotency_conflict"}`. Concurrent identical requests share one
execution. A duplicate still waiting after 30 seconds returns HTTP 409 with
`{"detail":"idempotency_in_progress"}`, without starting another execution.
Failed executions are not cached. The process-local cache holds at most 500
responses and may evict them earlier; restart or another replica does not share it.
