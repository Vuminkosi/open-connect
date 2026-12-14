# Transcription worker

`POST /internal/v1/execute` supports an optional `idempotencyKey`. Reusing a key
with the same normalized input replays a cached response for up to 15 minutes;
`requestId` may change between retries and is not part of the input fingerprint.
Reusing a key with different input returns HTTP 409 with
`{"detail":"idempotency_conflict"}`. Concurrent identical requests share one
execution. A duplicate still waiting after 30 seconds returns HTTP 409 with
`{"detail":"idempotency_in_progress"}`, without starting another execution.
Failed executions are not cached. The process-local cache holds at most 500
responses and may evict them earlier; restart or another replica does not share it.

The worker supports final transcription with an explicitly provisioned local CTranslate2 Whisper model. It does not download models. Obtain a compatible model through an approved process and supply its license and integrity metadata before enabling local execution. The synthetic engine is for explicit non-production testing only.

The authenticated `/internal/v1/realtime/local` WebSocket accepts mono 24 kHz PCM16 audio and emits a final transcript after `endStream`. It requires a verified local model and never falls back to cloud transcription. The host remains responsible for session authorization and privacy policy before forwarding audio or using the transcript. This endpoint does not provide interim transcripts.

The authenticated `GET /internal/v1/realtime/local/model-ready` checks whether a verified local model can load for that route and returns `200` with `modelReady: true` or `503` with `model_unavailable`. It never falls back to a cloud provider. This check does not reserve a capture slot, so a later request can still be unavailable. General worker readiness can be satisfied by a different configured serving path and does not establish local realtime readiness.

Prepare a JSON manifest with `workerKind` set to `transcription`, an exact `modelId` and `immutableRevision`, an approved `license`, and an `assets` array. Each asset specifies its `relativePath`, SHA-256 in `sha256`, and byte length in `sizeBytes`. The manifest must cover `model.bin`, `config.json`, `tokenizer.json`, and any other files in the model directory, including `preprocessor_config.json` when supplied. Without that optional file, the runtime uses its default preprocessing settings. The local importer copies and verifies each asset; it does not contact a model registry.

```sh
python -m openconnect_transcription.provision_local \
  --source /path/to/model --manifest /path/to/manifest.json --cache /models
```

Configure `TRANSCRIPTION_BACKEND=local-model`, `OC_WORKER_ENGINE=real`, `OC_TRANSCRIPTION_MODEL` to the manifest model ID, `TRANSCRIPTION_MODEL_REVISION` to its revision, and `OC_MODEL_CACHE_DIR` to the same cache directory. Set `OC_TRANSCRIPTION_FILE_URL` to an empty value to disable the optional cloud leg. The worker remains unready if the runtime cannot load the verified model. CPU is selected with `OC_MODEL_DEVICE=cpu`; GPU execution additionally requires a compatible runtime and device.

Automated adapter tests use a simulated model. They do not establish the accuracy, licensing, or performance of an operator-supplied model.
