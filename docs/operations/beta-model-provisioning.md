# Beta model provisioning

The LiveUI initializer defaults to `first-start-if-missing`. It downloads the
configured Hugging Face model at the immutable revision, verifies the configured
SHA-256, and atomically publishes the file into the persistent LiveUI model
volume. A matching cached file is reused; a corrupt file is replaced only after
the downloaded file passes verification. Downloads use bounded retries and a
separate initializer network. The serving worker verifies the existing cache and
does not download models.

Set `OC_BETA_LIVEUI_PROVISIONING_MODE=verify-existing-only` to require an
already verified cache. For an offline file import, set
`OC_BETA_LIVEUI_PROVISIONING_MODE=operator-import`, provide
`OC_BETA_LIVEUI_SOURCE_FILE`, and include
`docker-compose-beta-operator-import.yml` after the beta Compose file. The bind
source must already exist. The import verifies the configured digest and does
not overwrite an existing different artifact.

The Kokoro initializer follows LiveUI in the startup sequence and downloads its
model, configuration and supported voice artifacts from the pinned Kokoro
revision. Each artifact is verified before atomic publication; valid cached
files are reused. Set `OC_BETA_KOKORO_PROVISIONING_MODE=verify-existing-only`
for cache-only startup, or set it to `operator-import` and provide
`OC_BETA_KOKORO_SOURCE_DIR` when using the operator-import override.

Enabled security detectors, document intelligence and ClamAV currently use
their separate provisioning configuration.
