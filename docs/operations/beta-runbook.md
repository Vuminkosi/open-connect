# OpenConnect Production Beta Operator Runbook

This runbook covers deployment, preflight validation, readiness verification, key and certificate rotation, backup and fresh-host restore, rollback, failed-job recovery, and the declared supported scope for the canonical OpenConnect Production Beta stack (`docker-compose-beta.yml`).

> **Related operational guides:**
> - Catalog & pinned image manifest: `docs/operations/beta-catalog.md`
> - ClamAV signature provisioning: `docs/operations/beta-clamav.md`
> - Meta inference & egress proxy setup: `docs/operations/beta-meta-inference.md`

---

## 1. Prerequisites & Configuration

1. Copy `.env.beta.example` to a private, gitignored `.env.beta` file on the target host and populate every required variable and read-only secret/certificate mount directory (`OC_BETA_EDGE_TLS_DIR`, `OC_BETA_DOCS_TLS_DIR`, `OC_BETA_WORKER_TLS_DIR`, `OC_BETA_DOCS_WORKER_TLS_DIR`, `OC_BETA_APP_WORKER_TLS_DIR`, `OC_BETA_HOST_PRIVACY_SECRETS_DIR`, `OC_BETA_APP_KEY_CERT_DIR`, `OC_BETA_IMESSAGING_SECRETS_DIR`, `CLOUD_GATEWAY_SECRETS_DIR`, `CLOUD_*_WORKER_SECRETS_DIR`).
2. Never place real secrets in `.env.beta.example`, source control, container images, or client applications.
3. Verify the environment and Compose topology **before** building or starting containers:

```bash
# Fails closed on missing/placeholder secrets, fake backends, OC_TEST_MODE,
# overlapping trust pins, or unpinned model digests without printing secret values.
./scripts/beta/preflight.sh --env-file .env.beta

# Verify rendered Compose graph
docker compose --env-file .env.beta -f docker-compose-beta.yml config --quiet
```

---

## 2. Cold & Warm Bootstrap

### Cold start (empty persistent volumes)

```bash
docker compose --env-file .env.beta -f docker-compose-beta.yml build --pull
docker compose --env-file .env.beta -f docker-compose-beta.yml up -d --wait
```

Startup dependency order in `docker-compose-beta.yml`:
1. `postgres`, `nats`, `minio`, `clamav`, and `document-volume-init` initialize and pass healthchecks.
2. One-shot initialization jobs run idempotently: `cloud-migrate` (`OpenConnect.Docs.dll --migrate-only`), `application-migrate` (`OpenConnect.Docs.AssistantHost.dll --migrate-only`), `broker-init` (`scripts/beta/bootstrap.sh --mode broker`), `storage-init` (`scripts/beta/bootstrap.sh --mode storage`), and explicit `*-model-init` jobs.
3. Serving workers mount verified model caches **read-only** (`OC_MODEL_OFFLINE=true`, `verify-existing-only`). `worker-document` remains on `network_mode: none` with protected Unix-domain sockets.
4. `documentation-site`, `application-gateway`, `cloud-gateway`, `outbox-dispatcher`, `waf`, and `edge` start and pass healthchecks.

### Warm restart (populated persistent volumes)

```bash
docker compose --env-file .env.beta -f docker-compose-beta.yml up -d --wait
```

All migration and bootstrap jobs (`scripts/beta/bootstrap.sh`) are idempotent and preserve existing PostgreSQL schemas/data, JetStream streams/state, MinIO buckets/objects, Data Protection keys, and verified model caches.

---

## 3. Readiness & Health Interpretation

Always distinguish content health from full operational release readiness:

| Endpoint | Owner | Meaning |
|---|---|---|
| `GET /health/live` | Per service | Process is running and responsive (liveness only). |
| `GET /health/ready` | `documentation-site` | Documentation content & web host are serving. **Does not** prove Cloud DB, OIDC, or workers are ready. |
| `GET /health/release-ready` | `documentation-site` (`CloudReadinessService`) | Consolidated operational release readiness: verifies Cloud DB connectivity/migrations, `GatewayTrust`/`WorkerTrust`/`HostPrivacyTrust` bindings, OIDC discovery, and configured capabilities. Returns HTTP **503** when any required component is unready. |
| `GET /cloud/v1/health/ready` | `cloud-gateway` | Capability gateway readiness (authority trust, registered deployments, model/tokenizer readiness). |
| `GET /openconnect/v1/health/ready` | `application-gateway` (`OpenConnect.Docs.AssistantHost`) | Authenticated application runtime readiness (durable DB, Data Protection keys, configured reasoning/voice/security/document/messaging dependencies). |
| `GET /health/ready` | `worker-security` | Returns HTTP **503** if `OPENCONNECT_SCAN_TOKEN` is missing, any enabled model detector failed its smoke test, or ClamAV socket `zPING` fails. |

Run the release acceptance runner against the public edge after startup:

```bash
./scripts/beta/acceptance.sh --suite core --output artifacts/beta/core
./scripts/beta/acceptance.sh --suite security --output artifacts/beta/security
./scripts/beta/acceptance.sh --suite resilience --output artifacts/beta/resilience
./scripts/beta/acceptance.sh --suite capacity --output artifacts/beta/capacity
```

Any missing prerequisite or failed required gate exits nonzero and writes a content-free `summary.json` under the output directory.

---

## 4. Secret, Certificate, and Key Rotation

### 4.1 Application Data Protection & Identity Signing Keys (`OC_BETA_APP_KEY_CERT_DIR`)
1. Place the previous `.pfx` and `.pfx.password` in `OC_BETA_APP_KEY_PREVIOUS_CERTIFICATES_PATH` (`/run/openconnect-app-key/previous`) so existing protected sessions and encrypted records remain readable during the overlap window.
2. Install the new `certificate.pfx` and `password` in `OC_BETA_APP_KEY_CERT_DIR`.
3. Recreate `application-gateway` (`docker compose --env-file .env.beta -f docker-compose-beta.yml up -d application-gateway`).
4. Remove the retired certificate from the previous directory only after all old sessions/tokens have expired or been re-encrypted.

### 4.2 Fingerprint & Cursor Signing Keys (`CLOUD_GATEWAY_SECRETS_DIR/fingerprint-keys.json`)
1. Append the new `<keyId>:<base64-key>` line (32–64 decoded bytes) while retaining active previous key IDs for verification overlap.
2. Update `CLOUD_FINGERPRINT_ACTIVE_KEY_ID` in `.env.beta` to the new key ID.
3. Re-run `./scripts/beta/preflight.sh --env-file .env.beta` and restart `cloud-gateway` and `documentation-site`.

### 4.3 Service mTLS Certificates & Trust Pins
- `GatewayTrust`, `WorkerTrust` (inference, LiveUI, voice), and `HostPrivacyTrust` require **distinct** client certificates and SHA-256 fingerprints (`CLOUD_*_CERT_SHA256`).
- Rotate one service identity at a time: stage the new certificate/key in its secret directory, update the corresponding `CLOUD_*_CERT_SHA256` pin in `.env.beta`, verify with `./scripts/beta/preflight.sh --env-file .env.beta`, and recreate the affected service and `documentation-site`.

### 4.4 Durable Privacy Token Vault Keys
- `DurableTokenVault` supports multi-version key rings (`keyRing` + `activeKeyVersion`). Retain retired key versions in the key ring until all tokens encrypted under the previous version have expired and been purged via `PurgeExpiredAsync`.

---

## 5. Backup & Fresh-Host Restore

Docker Compose named volumes alone are **not** a backup. Back up all four durable state stores to off-host encrypted storage on a scheduled cadence:

1. **PostgreSQL (`POSTGRES_CLOUD_DB` and `POSTGRES_APP_DB`):**
   ```bash
   docker compose --env-file .env.beta -f docker-compose-beta.yml exec -T postgres \
     pg_dump -U "$POSTGRES_USER" -Fc "$POSTGRES_CLOUD_DB" > backup-cloud.dump
   docker compose --env-file .env.beta -f docker-compose-beta.yml exec -T postgres \
     pg_dump -U "$POSTGRES_USER" -Fc "$POSTGRES_APP_DB" > backup-app.dump
   ```
2. **MinIO Object Storage:** Mirror private quarantine/results buckets (`OC_DOCUMENT_QUARANTINE_BUCKET`, `OC_DOCUMENT_RESULTS_BUCKET`) preserving object versions.
3. **Data Protection Keys & Key Rings:** Back up the persistent Data Protection key volume and encrypted key-ring/certificate store separately with strict access controls.
4. **NATS JetStream:** Retain stream/consumer configuration (`infra/beta/nats.conf`, `scripts/beta/bootstrap.sh --mode broker`); durable application messages are sourced from PostgreSQL + outbox and replayed cleanly after stream rebuild.

### Fresh-Host Restore Procedure
1. Provision `.env.beta` and secret/certificate directories on the clean host and run `./scripts/beta/preflight.sh --env-file .env.beta`.
2. Restore the persistent Data Protection keys volume before starting `application-gateway`.
3. Start `postgres` and `minio`, restore `backup-cloud.dump` and `backup-app.dump` via `pg_restore`, and restore versioned MinIO buckets.
4. Run `docker compose --env-file .env.beta -f docker-compose-beta.yml up -d --wait` so `cloud-migrate`, `application-migrate`, `broker-init`, and `storage-init` converge idempotently.
5. Verify `/health/release-ready` returns HTTP 200, previously persisted conversations/documents/security evidence are readable by their owning tenants, and cross-tenant reads remain denied.

---

## 6. Rollback & Irreversible Migration Recovery

- **Schema-compatible rollback:** Pin `OC_BETA_IMAGE_TAG` and `OC_BETA_CATALOG_MANIFEST_FILE` back to the prior verified release manifest, run `./scripts/beta/preflight.sh --env-file .env.beta`, and redeploy with `docker compose --env-file .env.beta -f docker-compose-beta.yml up -d --wait`.
- **Irreversible schema migrations:** Do **not** run destructive down-migrations in place. Stop application/gateway writers, restore the pre-upgrade PostgreSQL dumps (`backup-cloud.dump`, `backup-app.dump`) and matching object-storage snapshot to a clean database state, then start the prior pinned release image manifest.

---

## 7. Failed-Job & Operational Recovery

- **Outbox backlog / broker outage:** Check `nats` and `outbox-dispatcher` logs (`docker compose -f docker-compose-beta.yml logs --tail=200 nats outbox-dispatcher`). Once `nats` recovers, `outbox-dispatcher` automatically reclaims expired leases and publishes pending rows with JetStream PUBACK fencing without duplicating completed effects.
- **Document extraction failures / stuck leases:** Document jobs use optimistic concurrency (`TransitionVersion`) and bounded leases (`LeaseExpiresAtUtc`). Failed/malformed/oversized/infected uploads remain in `Blocked` or `Failed` state and never release unscanned bytes; operators can inspect sanitized failure reason codes and cancel non-terminal jobs via `POST /openconnect/v1/documents/{id}/jobs/{jobId}/cancel`.
- **Security worker / ClamAV outage:** `worker-security` fails closed with HTTP **503** on `/health/ready` and inspection endpoints. Refresh ClamAV signatures per `docs/operations/beta-clamav.md`, verify `clamav` health, and confirm `/health/ready` returns HTTP 200 before resuming traffic.
- **Firewall traffic & trace investigation:** Open `/cloud/tenants/{tenantId}/security` (or query `GET /cloud/api/v1/tenants/{tenantId}/security/evidence/stats` and `GET /cloud/api/v1/tenants/{tenantId}/security/evidence/traces/{traceId}`) to inspect persisted traffic totals (`totalInspected`, `allowed`, `blocked`, `prevented`, `failed`, `unknown`, `uncorrelatable`) and drill into any `traceId` event chain. Zero raw prompts, documents, or tokens are logged.

---

## 8. Declared Supported Beta Scope

- **Deployment topology:** Single-host Docker Compose (`docker-compose-beta.yml`) with one configured region (`OC_BETA_REGION`) and single active `application-gateway` replica. Process/container restart recovery is supported; host/disk-loss recovery requires the off-host backup/restore procedure in Section 5.
- **Messaging:** `Governed` (host-governed authenticated encryption at rest with durable protected keys) is the supported default profile. `PrivateE2EE` remains explicitly unavailable (`capability_unavailable`, never silently downgraded) unless a verified cross-device endpoint protocol gate is enabled.
- **Document intelligence:** English OCR (`tesseract-ocr/tessdata_fast` via `workers/document-intelligence/config/beta.json`), bounded uploads up to **10 MiB** and **30 pages**, supported formats: PDF, PNG, JPEG, TIFF, executed inside offline (`network_mode: none`) sandboxed subprocesses with mandatory ClamAV scan-before-parse.
- **Mobile client (`samples/Mobile`):** Android (`net10.0-android`) Release APK is the supported mobile release target.
- **Security & privacy:** Enforces the configured detector/fencing/WAF policies fail-closed with persisted content-free evidence (`openconnect.security-evidence.v1`). Published coverage reflects only detectors that passed startup smoke verification.
