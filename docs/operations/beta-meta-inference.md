# Beta Meta inference configuration

The Meta inference overlay configures the Cloud inference worker to call the
Meta Model API through a restricted egress relay. This configuration remains
subject to the production beta release gates, including disposable stack
startup, failure testing, and an authenticated provider test. A successful
preflight does not establish provider availability or deployment readiness.

## Provider contract and secrets

The provider contract is versioned with the deployment at
`infra/beta/meta-provider-contract.json`. `bootstrap-assets-init` publishes it
to `/bootstrap-assets/current/infra/meta-provider-contract.json`, and the
inference worker, the Cloud gateway and the catalog initializer load it from
there. No host contract file is mounted, so there is no
`OC_BETA_META_CONTRACT_FILE`. The committed contract declares:

```json
{
  "schemaVersion": "openconnect.cloud.meta-contract/v1",
  "provider": "meta-model-api",
  "origin": "https://api.meta.ai/v1",
  "modelId": "muse-spark-1.3-contributor",
  "modelRevision": "provider-managed-unversioned",
  "contextWindow": 1048576
}
```

The contract must contain exactly these fields. Change that repository file
when the approved provider revision changes; because the file is baked into the
`openconnect-docs` image, rebuild the images before rerunning
`bootstrap-assets-init`. `CLOUD_INFERENCE_MODEL_DIGEST` is not a digest of this
file: it is recorded in the generated deployment catalog as the model artifact
digest, and `catalog-manifest-init` fails closed on an empty or malformed
value. Neither field verifies the weights or revision of the externally hosted
model.

Supply the Meta API credential directly as `OpenConnect__Meta__ApiKey` in the
deployment environment file. `meta-key-init` publishes it to the restricted
`oc_beta_meta_api_key` volume, which the workers mount read-only, so worker
configuration is unchanged. The former host-file input
(`OC_BETA_META_API_KEY_FILE`) is no longer read, and preflight rejects an
environment file that still sets it. The value must be printable ASCII with no
spaces, surrounding whitespace or additional lines. The relay credential is
generated rather than provisioned: `meta-token-init` writes it to the
`oc_beta_meta_proxy_token` volume, so there is no `OC_BETA_META_PROXY_TOKEN_FILE`.
Store the key using the deployment environment's secret management controls, and
verify on the target host that the inference worker (UID 10001) and the relay
(UID 1000) can read their mounted volumes without making the credential broadly
readable.

In the beta environment file, set these values in addition to the other
required beta settings:

```dotenv
OC_BETA_IMAGE_TAG=<locally-built-image-tag>
OpenConnect__Meta__ApiKey=<meta-api-key>
CLOUD_INFERENCE_MODEL_ID=muse-spark-1.3-contributor
CLOUD_INFERENCE_MODEL_REVISION=provider-managed-unversioned
CLOUD_INFERENCE_MODEL_DIGEST=sha256:<model-artifact-digest>
```

`CLOUD_INFERENCE_PROVIDER`, `CLOUD_INFERENCE_CONTRACT_VERSION` and the provider
contract path already have these Meta-first defaults in the base file, and the
overlay pins the provider and contract path again. Keep
`CLOUD_INFERENCE_TOKENIZER_ENABLED=true`. The overlay does not change service
gating: `inference-model-init` keeps its base `local-fallback` gating, and
Compose appends `profiles` when merging, so enabling that profile also requires
`docker-compose-beta-local-fallback.yml` and its `OC_LOCAL_*` inputs. Other beta
workers still require their own approved model assets and configuration.

The `inference.chat` record in the generated deployment catalog must use the
same deployment ID, endpoint reference, region, model ID, revision, contract
version and model digest as the configuration. `catalog-manifest-init` derives
it from the same environment values and writes it to the
`oc_beta_catalog_manifest` volume, which `catalog-init` reads at
`/run/openconnect-catalog/catalog.json`. Its image digest identifies the
inference worker image; bootstrap validates the supplied image digest's format
but does not compare it to the running image.

## Validate the selected configuration

Run the configuration checks from the repository root, substituting the
environment file path:

```sh
./scripts/beta/preflight.sh --env-file <env-file>
docker compose --env-file <env-file> -f docker-compose-beta.yml -f docker-compose-beta-meta.yml config --quiet
docker compose --env-file <env-file> -f docker-compose-beta.yml -f docker-compose-beta-meta.yml build
```

Use the same two Compose files for the deployment, and build the locally built
images before the first `up`. `up` reuses a locally present image, but for a
missing local-only `openconnect-*` tag it attempts a pull that is denied because
the tag is never published, then falls back to building that service, while
pinned third-party images are pulled as usual. Building first avoids the failed
pull and the unplanned build. Do not use `--skip-file-checks` as release
evidence. Preflight checks the required values; it does not verify container
file permissions, the actual provider credential, the deployed images or a
model response.

The relay only accepts authenticated CONNECT requests to `api.meta.ai:443`.
The worker's provider traffic uses TLS through that relay. Verify the actual
runtime network boundaries and provider request on the target infrastructure.
The worker explicitly sends `store: false` on chat-completion requests; review
the provider's applicable data handling terms separately. Meta describes this
field as controlling storage of output for model distillation or evaluations;
it does not by itself establish zero data retention. Meta offers a separate
[zero data retention option](https://dev.meta.ai/help/policies-and-privacy/zero-data-retention)
for qualified teams, subject to its documented exceptions. Verify the actual
account's settings and terms before authorizing tenant data for external use.

## Tenant and application authorization

Catalog registration does not grant access to tenants or applications. Sign in
with the Cloud identity provider and obtain a request token from
`GET /cloud/api/v1/antiforgery`. Keep the authenticated session and antiforgery
cookie together, and send the returned `requestToken` in the `X-CSRF-TOKEN`
header for the following changes.

Create a tenant with `POST /cloud/api/v1/tenants` and JSON
`{"name":"<tenant-name>"}`. The authenticated subject becomes its Owner.
Use the returned tenant ID to create an application with
`POST /cloud/api/v1/tenants/{tenantId}/applications` and JSON
`{"name":"<application-name>","environment":"Production"}`. The caller must
be authorized to administer applications in that tenant. Retain the returned
application ID for the configuration below.

The deployment region must be approved in both the operator's capability
catalog and the tenant's region policy. An operator reads
`GET /cloud/api/v1/operator/capabilities/inference.chat/regions` and updates
it with `PUT` to the same path, the returned `ETag` as `If-Match`, an
antiforgery token, and JSON such as
`{"allowedRegions":["<deployment-region>"],"verified":true}`. Mark regions
verified only after checking the provider and deployment's actual data
residency. The value must match the region in the registered deployment.

A tenant Owner or Administrator reads and updates each of these policies:

- `/cloud/api/v1/tenants/{tenantId}/region-policy`, with JSON
  `{"allowedRegions":["<deployment-region>"]}`.
- `/cloud/api/v1/tenants/{tenantId}/inference-model-policy`, with JSON
  `{"allowedModels":["muse-spark-1.3"]}`.

For each policy, send `GET` first and use its quoted `ETag` as `If-Match`
on the `PUT`, together with the antiforgery token. A new policy returns an
empty list and revision zero. Each `PUT` replaces the entire list, so retain
any other regions or models that should remain allowed. Re-read after a
conflict. A missing model policy or a region absent from either approved list
causes admission to fail closed.

Configure the applicable capability availability, region selection,
entitlements, credentials and quotas. A tenant
Owner or Administrator must also explicitly approve the Meta provider for the
specific application and model.

After the platform operator grants the `inference.chat` entitlement and makes
the capability available, an authorized tenant administrator enables the
tenant selection with `PUT /cloud/api/v1/tenants/{tenantId}/capabilities/inference.chat`,
then the application selection with
`PUT /cloud/api/v1/tenants/{tenantId}/applications/{applicationId}/capabilities/inference.chat`.
Send `{"enabled":true}`, an antiforgery token and `If-Match` with the current
selection revision. A selection that has never been configured starts at
revision zero. Required dependencies must already be enabled; a stale revision
or missing dependency is rejected. Read the tenant or application capabilities
endpoint before retrying a conflict.

An Owner or Administrator can issue an application credential with
`POST /cloud/api/v1/tenants/{tenantId}/applications/{applicationId}/credentials`.
Supply JSON with `scopes` including `inference.chat` and a future UTC
`expiresAt`. Store the returned `secret` securely when issued: it is shown once
and cannot be recovered from the credential listing. This application
credential is distinct from the Meta provider API key.

The approval endpoint is
`/cloud/api/v1/tenants/{tenantId}/applications/{applicationId}/external-inference/meta-model-api?modelId=muse-spark-1.3`.
An authenticated `GET` returns the current `allowed` value and revision in an
`ETag`; no existing approval is represented by `allowed: false` and revision
zero. An authenticated `PUT` with JSON `{"allowed":true}`, a valid antiforgery
token, and `If-Match` containing the quoted current revision changes that
approval. A stale revision returns a conflict; read the current value before
retrying. Revocation uses the same flow
with `{"allowed":false}`.

Approval is one required control, not proof that a particular request is
authorized. The request must also pass the normal privacy and execution checks.

The current Meta quote reserves the entire 1,048,576-token context window as
the input upper bound, plus the requested maximum output tokens, for every
request. The applicable quota must have that much capacity available or
admission will reject the request; concurrent requests each require their own
reservation. This is a conservative reservation, not a prediction of actual
token consumption. Successful provider responses are settled using the
reported token usage. A request with unknown provider usage may remain held for
reconciliation.

`CLOUD_INFERENCE_MODEL_CONTEXT_TOKENS` and `CLOUD_INFERENCE_MODEL_THREADS`
configure the local GGUF runtime and do not change the Meta context bound or
the remote model's execution settings.

A platform operator can create the application's token bucket with `PUT`
to `/cloud/api/v1/operator/tenants/{tenantId}/applications/{applicationId}/quotas/{bucketId}`.
Choose a new nonzero bucket UUID, use the operator's authenticated session
and antiforgery token, and set `If-Match: "0"` for creation. For example,
replace the period with the intended UTC billing period:

```json
{
  "capabilityId": "inference.chat",
  "unit": "token",
  "periodStart": "2027-01-01T00:00:00Z",
  "periodEnd": "2027-02-01T00:00:00Z",
  "limit": 1052672
}
```

This example provides the reservation capacity for one request with a maximum
output of 4,096 tokens, assuming no other consumed or reserved usage. Select a
limit and period appropriate for the application's budget and expected
concurrency. Bucket periods for the same application, capability and unit
cannot overlap. For an existing bucket, `GET` the same path and use its `ETag`
in `If-Match` when changing the limit. The operator role does not replace the
tenant Owner or Administrator approval described above.

Meta's [input token counting endpoint](https://dev.meta.ai/docs/prompt-caching)
counts a Responses API request; this integration sends Chat Completions
requests. Its count is therefore not used as a bound for the current request
format. Calling that endpoint would also send the input to Meta before the
current quota reservation and execution claim, so adopting it requires a
separately authorized egress flow and a verified accounting contract.
