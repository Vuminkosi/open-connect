# OpenConnect Production Beta Operator Runbook

This runbook covers deployment, preflight validation, readiness verification, key and certificate rotation, backup and fresh-host restore, rollback, failed-job recovery, and the declared supported scope for the canonical OpenConnect Production Beta stack (`docker-compose-beta.yml`).

> **Related operational guides:**
> - Deployment catalog & release image digests: `docs/operations/beta-catalog.md`
> - ClamAV signature provisioning: `docs/operations/beta-clamav.md`
> - Meta inference & egress proxy setup: `docs/operations/beta-meta-inference.md`

---

## 1. Prerequisites & Configuration

1. Copy `.env.beta.example` to a private, gitignored `.env.beta` file on the target host and populate the required inputs: `OC_BETA_PUBLIC_HOST`, `OC_BETA_IMAGE_TAG`, `OC_BETA_RELEASE_INFERENCE_IMAGE_DIGEST`, `OC_BETA_RELEASE_LIVEUI_IMAGE_DIGEST`, `OC_BETA_RELEASE_VOICE_IMAGE_DIGEST`, `CLOUD_LIVEUI_MODEL_LICENSE_ACCEPTED`, `CLOUD_LIVEUI_MODEL_ARTIFACT_REVIEWED` (both exactly `true`), the Meta API key supplied directly as `OpenConnect__Meta__ApiKey`, and at least one identity provider: the OIDC inputs (`CLOUD_OIDC_AUTHORITY`, `CLOUD_OIDC_CLIENT_ID`, `CLOUD_OIDC_CLIENT_SECRET`) or the local identity inputs described in Section 1.1. The three catalog image digests are a local-build input; a rendered production release bundle substitutes them.
2. PostgreSQL, NATS, MinIO, worker, cloud, application-identity, PKI and outbox credentials are generated at first boot into named volumes by one-shot initialization services. Do not provision them on the host.
3. Public TLS is obtained through ACME over the public HTTP port by default, and ACME always validates against the system trust store. Set `OC_BETA_EDGE_TLS_DIR` only to import an operator certificate directory instead; it must contain `server.crt` (the leaf, optionally with its chain) and `server.key` (the matching private key). The directory may also contain `ca.crt`: when present, the leaf is validated against that anchor instead of the public system store for this import only. A certificate that is not publicly issued is only appropriate behind a TLS-terminating proxy or tunnel, or for clients that already trust that CA. The remaining host path settings in `.env.beta.example` (`OC_BETA_APP_KEY_CERT_DIR`, `OC_BETA_IMESSAGING_SECRETS_DIR`, `CLOUD_GATEWAY_SECRETS_DIR`, `CLOUD_INFERENCE_WORKER_SECRETS_DIR`, `CLOUD_LIVEUI_WORKER_SECRETS_DIR`, `OC_BETA_INFERENCE_SOURCE_FILE`, `OC_BETA_TRANSCRIPTION_SOURCE_DIR`, `OC_BETA_TRANSCRIPTION_MANIFEST_FILE`) are optional legacy import or local-fallback inputs; leave them empty for a generated deployment.
4. Never place real secrets in `.env.beta.example`, source control, container images, or client applications.
5. Verify the environment and Compose topology **before** building or starting containers:

```bash
# Fails closed on missing or placeholder required values, missing or non-canonical
# catalog image digests, acknowledgements that are not exactly `true`, a malformed
# public host or image tag, an invalid port or privacy mode, and an unreadable
# optional import path, without printing secret values.
./scripts/beta/preflight.sh --env-file .env.beta

# Verify rendered Compose graph
docker compose --env-file .env.beta -f docker-compose-beta.yml config --quiet
```

> **Local fallback prerequisites:** `OC_BETA_LOCAL_FALLBACK_ENABLED=true` does not by itself enable a fallback. It requires the `local-fallback` Compose profile and the `docker-compose-beta-local-fallback.yml` overlay (the only place that sets `OPENCONNECT_CLOUD_FALLBACK_PROVIDER`), the `OC_LOCAL_INFERENCE_*` and `OC_LOCAL_TRANSCRIPTION_*` model identity, revision, digest, licence-acceptance and artifact-review inputs, and a model source (`OC_BETA_INFERENCE_SOURCE_FILE`, `OC_BETA_TRANSCRIPTION_SOURCE_DIR`, `OC_BETA_TRANSCRIPTION_MANIFEST_FILE`). Enabling the flag without them closes the Meta runtime and inference stops answering.

### 1.1 Choosing an identity provider

`documentation-site` requires at least one enabled identity provider. The external OIDC provider (`CLOUD_OIDC_ENABLED`, default `true`) and the built-in local provider (`CLOUD_LOCAL_IDENTITY_ENABLED`, default `false`) can be enabled independently, together, or — for a local-only deployment — with OIDC disabled. The Compose files interpolate every `CLOUD_OIDC_*` value empty-safe on `documentation-site`, so a disabled OIDC provider renders empty strings and the stack still starts.

Local identity is configured with these names only; preflight enforces the contract without printing values:

| Setting | Compose variable | Rule |
|---|---|---|
| Enabled | `CLOUD_LOCAL_IDENTITY_ENABLED` | Exactly `true` or `false`. |
| Issuer | `CLOUD_LOCAL_IDENTITY_ISSUER` | `local:` plus a lowercase host label (at most 254 characters after the scheme); must not equal `CLOUD_OIDC_AUTHORITY` or `https://accounts.google.com`. |
| Bootstrap email | `CLOUD_LOCAL_ADMIN_EMAIL` | Sign-in identifier only: one address, a single `@`, no whitespace. Used as the lookup and display value; the persisted subject is the opaque account identifier, never the email. |
| Bootstrap password | `CLOUD_LOCAL_ADMIN_PASSWORD` or `CLOUD_LOCAL_ADMIN_PASSWORD_FILE` | Exactly one source; prefer the `_FILE` form. At least 12 characters, not the account email or its local part, not the organization name, and not a common password (see Section 4.5). |
| Organisation | `CLOUD_LOCAL_ORG_NAME` | Required when local identity is enabled. |
| Credential sync | `CLOUD_LOCAL_SYNC_CREDENTIALS` | Defaults to `true`; keeps the stored credential aligned with the bootstrap administrator. |

### 1.2 Local identity sign-in

1. Set `CLOUD_LOCAL_IDENTITY_ENABLED=true`, `CLOUD_LOCAL_IDENTITY_ISSUER`, `CLOUD_LOCAL_ADMIN_EMAIL`, `CLOUD_LOCAL_ORG_NAME`, and exactly one password source. Prefer `CLOUD_LOCAL_ADMIN_PASSWORD_FILE`: the file path is validated on the host by preflight and must also be readable at the same path inside the `documentation-site` container, so add a read-only mount through an operator override when the path is not already present in the image.
2. Run `./scripts/beta/preflight.sh --env-file .env.beta`, then recreate the service so the environment is re-read:

```bash
docker compose --env-file .env.beta -f docker-compose-beta.yml up -d documentation-site
```

3. Open the public host and sign in with `CLOUD_LOCAL_ADMIN_EMAIL` and the bootstrap password. The email address is only the sign-in identifier: the authenticated subject is an opaque account identifier (a generated account GUID in `N` format), so local subjects never alias an OIDC or Google subject and the email is never used as the subject. The person created from the bootstrap values is a member of the organization named by `CLOUD_LOCAL_ORG_NAME`.
4. Local sessions are rejected once the provider is disabled or the credential changes; see Section 4.5.

---

## 2. Cold & Warm Bootstrap

### Cold start (empty persistent volumes)

```bash
docker compose --env-file .env.beta -f docker-compose-beta.yml build --pull
docker compose --env-file .env.beta -f docker-compose-beta.yml up -d --wait
```

The Compose file uses locally built images tagged with `OC_BETA_IMAGE_TAG`. `up` and `run` reuse a locally present image; for a missing local-only `openconnect-*` tag they attempt a pull that is denied because the tag is never published, then fall back to building that service, while pinned third-party images are pulled as usual. Build first (`docker compose --env-file .env.beta -f docker-compose-beta.yml build`) to avoid the failed pull and the unplanned build. Record each built catalog image ID (`docker image inspect --format '{{.Id}}' openconnect-cloud-inference-worker:<tag>`, and the liveui-worker and worker-kokoro equivalents) in the three `OC_BETA_RELEASE_*_IMAGE_DIGEST` values before starting; `catalog-manifest-init` rejects an empty, non-canonical, or all-zero digest.

Startup dependency order in `docker-compose-beta.yml`:
1. `postgres`, `nats`, `minio`, and `clamav` initialize and pass healthchecks; the `*-volume-init` jobs prepare volume ownership first.
2. One-shot initialization jobs run idempotently: the credential, PKI, deployment-binding and catalog-manifest initializers; `database-init`; `cloud-migrate` (`OpenConnect.Docs.dll --migrate-only`), `application-migrate` (`OpenConnect.Docs.AssistantHost.dll --migrate-only`), `catalog-init`, `broker-init` (`scripts/beta/bootstrap.sh --mode broker`), `storage-init` (`scripts/beta/bootstrap.sh --mode storage`), and explicit `*-model-init` jobs.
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
| `GET /health/ready` | `worker-security` | Returns HTTP **503** if its scan token from the `oc_beta_scan_token` volume is missing, any enabled model detector failed its smoke test, or ClamAV socket `zPING` fails. |

Run the release acceptance runner against the public edge after startup:

```bash
./scripts/beta/acceptance.sh --suite core --output artifacts/beta/core
./scripts/beta/acceptance.sh --suite security --output artifacts/beta/security
./scripts/beta/acceptance.sh --suite resilience --output artifacts/beta/resilience
./scripts/beta/acceptance.sh --suite capacity --output artifacts/beta/capacity
```

Any missing prerequisite or failed required gate exits nonzero and writes a content-free `summary.json` under the output directory.

### Local development access (no edge)

`docker-compose-beta-dev.yml` is a **local-development-only** overlay that publishes selected application ports directly on the loopback interface, so an operator can reach the running stack on their own machine without going through `edge` (which enforces the `Host: ${OC_BETA_PUBLIC_HOST}` header and tunnels traffic). Apply it on top of the base beta stack, for the exposed services only:

```bash
docker compose --env-file .env -f docker-compose-beta.yml -f docker-compose-beta-dev.yml up -d --no-deps documentation-site application-gateway cloud-gateway
```

| URL | Service / port | Purpose |
|---|---|---|
| `https://localhost:8443/cloud/sign-in` | `documentation-site` (`8443`) | Primary local entry point (HTTPS). Use this for sign-in and any authenticated browsing. |
| `http://localhost:8080/health/ready` | `documentation-site` (`8080`) | Plain-HTTP health and latency probing of the docs host. |
| `http://localhost:8098/health/ready` | `application-gateway` (`8098`) | Assistant/API gateway health. |
| `http://localhost:8091/cloud/v1/health/ready` | `cloud-gateway` (`8091`) | Cloud control-plane gateway health. |

Notes:

- **Every publish is bound to `127.0.0.1` only.** Verify with `docker port`; never change a mapping to `0.0.0.0`, and never expose these ports beyond the local machine.
- **Sign-in requires the HTTPS URL.** The application sets `__Host-` prefixed `Secure` cookies; browsers only store and return them over HTTPS, so authentication will not complete over the plain-HTTP `8080` mapping.
- The overlay bypasses `edge` and `waf` entirely. It adds no authentication of its own: existing authentication, antiforgery, rate limiting, TLS and host checks are unchanged, but traffic that reaches these ports is not WAF-inspected. Treat it as a developer convenience, not a deployment mode.
- The overlay adds a dev-only non-internal bridge (`beta-dev-loopback`, IP masquerading disabled) so loopback publishes take effect for `application-gateway` and `cloud-gateway`; without it Docker drops host publishes because those services sit only on the `internal: true` `beta-private` network.
- Certificate warnings are expected: `documentation-site` serves the internal PKI server certificate (`CN=authority-server`, issued by the OpenConnect internal authority), not the public edge certificate.
- Applying the base file again without the overlay recreates these services and removes the local port publishes; re-apply the overlay to restore access.

---

## 4. Secret, Certificate, and Key Rotation

### 4.1 Application Data Protection & Identity Signing Keys
1. `pki-init` generates the Data Protection certificate and password into the `oc_beta_pki_app_protection` volume, and the Data Protection key ring is persisted in `oc_beta_app_keys`. `app-identity-init` generates the application identity-signing and replay-cursor keys into `oc_beta_app_identity` and `oc_beta_app_replay_key`. No operator-supplied certificate is required; back these volumes up as described in Section 5.
2. During a certificate overlap window, retain the previous certificate directory and set `OC_BETA_APP_KEY_PREVIOUS_CERTIFICATES_PATH` to its container path so existing protected sessions and encrypted records remain readable.
3. Recreate `application-gateway` (`docker compose --env-file .env.beta -f docker-compose-beta.yml up -d application-gateway`).
4. Remove the retired certificate material only after all old sessions/tokens have expired or been re-encrypted.
5. `OC_BETA_APP_KEY_CERT_DIR` is an optional legacy import for a host that already holds an `identity-signing-key` file; it is required when initializing against an existing application database, and initialization fails closed if the imported key conflicts with existing state.

### 4.2 Fingerprint & Cursor Signing Keys
1. `cloud-secrets-init` generates the gateway fingerprint key ring into the `oc_beta_cloud_gateway_secrets` volume, together with the distinct inference and LiveUI worker tokens. `CLOUD_GATEWAY_SECRETS_DIR`, `CLOUD_INFERENCE_WORKER_SECRETS_DIR` and `CLOUD_LIVEUI_WORKER_SECRETS_DIR` are the legacy import path; they are required only when initializing against an existing database and must then contain the complete key ring and token set.
2. The active key ID is `CLOUD_FINGERPRINT_ACTIVE_KEY_ID` (default `v1`). Changing it after first boot is rejected (`cloud_secret_rotation_required`) rather than applied silently, so schedule a controlled rotation instead of editing it in place.
3. Re-run `./scripts/beta/preflight.sh --env-file .env.beta` and restart `cloud-gateway` and `documentation-site` after any approved rotation.

### 4.3 Service mTLS Certificates & Trust Pins
- `pki-init` generates **distinct** client certificates for `GatewayTrust`, `WorkerTrust` (inference, LiveUI, voice) and `HostPrivacyTrust`, and publishes their SHA-256 fingerprints into the generated service settings. No operator-supplied certificate or pin is required.
- `CLOUD_GATEWAY_TRUST_CERT_SHA256`, `CLOUD_INFERENCE_WORKER_CERT_SHA256`, `CLOUD_LIVEUI_WORKER_CERT_SHA256`, `CLOUD_VOICE_WORKER_CERT_SHA256` and `CLOUD_HOST_PRIVACY_CERT_SHA256` are **optional** import assertions for adopting existing PKI state; when set they must match the generated fingerprint or initialization fails closed (`pki_existing_pin_conflict`).
- Rotate one service identity at a time through an approved PKI regeneration, verify with `./scripts/beta/preflight.sh --env-file .env.beta`, and recreate the affected service and `documentation-site`.

### 4.4 Durable Privacy Token Vault Keys
- `DurableTokenVault` supports multi-version key rings (`keyRing` + `activeKeyVersion`). Retain retired key versions in the key ring until all tokens encrypted under the previous version have expired and been purged via `PurgeExpiredAsync`.

### 4.5 Local Identity Bootstrap Credential
1. **No default credential.** No administrator name, password, or organization identity is shipped, and nothing is seeded while the provider is disabled. Enabling the provider with incomplete configuration stops startup; a missing value never falls back to a built-in one.
2. **Prefer the file form.** Supply the password through `CLOUD_LOCAL_ADMIN_PASSWORD_FILE` rather than `CLOUD_LOCAL_ADMIN_PASSWORD`: an environment value is readable through `docker inspect` and `docker compose config`, while the file form keeps the credential in a mounted secret. The path is validated by preflight on the host and must also be readable inside `documentation-site`.
3. **Password policy.** At least 12 characters, and not the account email or its local part, not the organization name, and not a common password. The application enforces this at startup and fails closed with a stable code; preflight applies the same minimum length, identity comparisons and common-password deny list so a weak value is rejected before deployment.
4. **Rotation.** Replace the value behind `CLOUD_LOCAL_ADMIN_PASSWORD_FILE` (or `CLOUD_LOCAL_ADMIN_PASSWORD`), run `./scripts/beta/preflight.sh --env-file .env.beta`, then recreate the service:

```bash
docker compose --env-file .env.beta -f docker-compose-beta.yml up -d documentation-site
```

   With `CLOUD_LOCAL_SYNC_CREDENTIALS=true` (the default) the changed credential is re-hashed at startup and the security stamp rotates, so sessions issued under the previous password no longer validate and the administrator signs in again. A credential change that left an existing session valid with a stale stamp is forbidden.
5. **Disable.** Set `CLOUD_LOCAL_IDENTITY_ENABLED=false` and recreate `documentation-site`. Request validation rejects local sessions as soon as the provider is disabled, before any database access, so revocation does not depend on the database being reachable. Other enabled providers (OIDC) remain usable. Disabling the provider does not remove the provisioned administrator, organization, or membership; removing them is a separate operator action. Never leave a deployment with OIDC and local identity both disabled — preflight and release readiness both fail closed.
6. **Single administrator lockout.** Exactly one bootstrap administrator is provisioned and there is no self-service reset and no second local administrator. Losing the credential, or disabling local sign-in before the external provider is proven, is an operator decision: confirm the OIDC path works first and treat recovery as an out-of-band action.
7. **Issuer integrity.** `CLOUD_LOCAL_IDENTITY_ISSUER` identifies local sessions. Changing it invalidates local sessions and is only supported together with a planned re-sign-in; it must never equal `CLOUD_OIDC_AUTHORITY`.
8. Run `./scripts/beta/preflight.sh --env-file .env.beta` after any change; it reports failures by variable name only and never prints the credential.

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
3. **Data Protection Keys, Identity Keys & PKI:** Back up the Data Protection key ring (`oc_beta_app_keys`) together with the certificate that protects it (`oc_beta_pki_app_protection`), the application identity-signing and replay-cursor keys (`oc_beta_app_identity`, `oc_beta_app_replay_key`), and the PKI state and export volumes. Keep them under strict access controls.
4. **NATS JetStream:** Retain stream/consumer configuration (`infra/beta/nats.conf`, `scripts/beta/bootstrap.sh --mode broker`); durable application messages are sourced from PostgreSQL + outbox and replayed cleanly after stream rebuild.

### Fresh-Host Restore Procedure
1. Provision `.env.beta` with the required values on the clean host, leave the optional import paths empty, and run `./scripts/beta/preflight.sh --env-file .env.beta`. Initialization generates the deployment credentials and PKI, except where restored state requires the original material: a populated PostgreSQL data directory requires the original database credential (`postgres_existing_credential_required`), and an existing application database requires its original identity-signing key.
2. Restore the Data Protection key ring together with the certificate that protects it, and restore the application identity-signing and replay-cursor keys, before the stack starts `application-gateway`. Restore the `oc_beta_app_identity` and `oc_beta_app_replay_key` volumes, or import the original `identity-signing-key` through `OC_BETA_APP_KEY_CERT_DIR`; restored records signed with a key that is not restored will not verify.
3. Start `postgres` and `minio`, restore `backup-cloud.dump` and `backup-app.dump` via `pg_restore`, and restore versioned MinIO buckets.
4. Run `docker compose --env-file .env.beta -f docker-compose-beta.yml up -d --wait` so `cloud-migrate`, `application-migrate`, `broker-init`, and `storage-init` converge idempotently.
5. Verify `/health/release-ready` returns HTTP 200, previously persisted conversations/documents/security evidence are readable by their owning tenants, and cross-tenant reads remain denied.

---

## 6. Rollback & Irreversible Migration Recovery

- **Schema-compatible rollback:** Set `OC_BETA_IMAGE_TAG` back to the prior verified release tag and confirm the matching local images are still present (`docker image ls`), run `./scripts/beta/preflight.sh --env-file .env.beta`, and redeploy with `docker compose --env-file .env.beta -f docker-compose-beta.yml up -d --wait`. If the prior images are absent, rebuild them from the corresponding source revision before deploying.
- **Irreversible schema migrations:** Do **not** run destructive down-migrations in place. Stop application/gateway writers, restore the pre-upgrade PostgreSQL dumps (`backup-cloud.dump`, `backup-app.dump`), the matching object-storage snapshot, and the matching Data Protection and identity key material to a clean database state, then deploy the prior verified release tag.

---

## 7. Failed-Job & Operational Recovery

- **Outbox backlog / broker outage:** Check `nats` and `outbox-dispatcher` logs (`docker compose --env-file .env.beta -f docker-compose-beta.yml logs --tail=200 nats outbox-dispatcher`). Once `nats` recovers, `outbox-dispatcher` automatically reclaims expired leases and publishes pending rows with JetStream PUBACK fencing without duplicating completed effects.
- **Document extraction failures / stuck leases:** Document jobs use optimistic concurrency (`TransitionVersion`) and bounded leases (`LeaseExpiresAtUtc`). Failed/malformed/oversized/infected uploads remain in `Blocked` or `Failed` state and never release unscanned bytes; operators can inspect sanitized failure reason codes and cancel non-terminal jobs via `POST /openconnect/v1/documents/{id}/jobs/{jobId}/cancel`.
- **Security worker / ClamAV outage:** `worker-security` fails closed with HTTP **503** on `/health/ready` and inspection endpoints. Confirm `clamav` health and signature currency (the base topology refreshes through `clamav-egress`; `docs/operations/beta-clamav.md` covers the offline overlay), and confirm `/health/ready` returns HTTP 200 before resuming traffic.
- **Firewall traffic & trace investigation:** Open `/cloud/tenants/{tenantId}/security` (or query `GET /cloud/api/v1/tenants/{tenantId}/security/evidence/stats` and `GET /cloud/api/v1/tenants/{tenantId}/security/evidence/traces/{traceId}`) to inspect persisted traffic totals (`totalInspected`, `allowed`, `blocked`, `prevented`, `failed`, `unknown`, `uncorrelatable`) and drill into any `traceId` event chain. Zero raw prompts, documents, or tokens are logged.

---

## 8. Declared Supported Beta Scope

- **Deployment topology:** Single-host Docker Compose (`docker-compose-beta.yml`) with one configured region (`OC_BETA_REGION`) and single active `application-gateway` replica. Process/container restart recovery is supported; host/disk-loss recovery requires the off-host backup/restore procedure in Section 5.
- **Messaging:** `Governed` (host-governed authenticated encryption at rest with durable protected keys) is the supported default profile. `PrivateE2EE` remains explicitly unavailable (`capability_unavailable`, never silently downgraded) unless a verified cross-device endpoint protocol gate is enabled.
- **Document intelligence:** English OCR (`tesseract-ocr/tessdata_fast` via `workers/document-intelligence/config/beta.json`), bounded uploads up to **10 MiB** and **30 pages**, supported formats: PDF, PNG, JPEG, TIFF, executed inside offline (`network_mode: none`) sandboxed subprocesses with mandatory ClamAV scan-before-parse.
- **Mobile client (`samples/Mobile`):** Android (`net10.0-android`) Release APK is the supported mobile release target.
- **Security & privacy:** Enforces the configured detector/fencing/WAF policies fail-closed with persisted content-free evidence (`openconnect.security-evidence.v1`). Published coverage reflects only detectors that passed startup smoke verification.
