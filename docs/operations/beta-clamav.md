# Beta ClamAV signature provisioning

The beta scanner runs as a non-root user without network access. In the base
topology `clamav-database-init` seeds the signature database and the
long-running `clamav-refresh` service keeps it current through the
authenticated `clamav-egress` relay; the scanner container itself has no
network. This page covers the alternative offline import path, which replaces
that relay-backed refresh with an operator-provided signature set applied with
`docker-compose-beta-offline-clamav.yml`. Only that path disables downloading.

For the offline import path, the deployment operator must obtain approved,
current ClamAV CVD files through the organization's approved signature
distribution process.

Place `main.cvd` and `daily.cvd` in an operator-provided source directory.
`bytecode.cvd` may also be supplied. Create a JSON manifest with a lowercase
SHA-256 digest for the bytes of each included file:

```json
{
  "files": {
    "main.cvd": "sha256:<main-digest>",
    "daily.cvd": "sha256:<daily-digest>"
  }
}
```

Set `OC_BETA_CLAMAV_SOURCE_DIR` and `OC_BETA_CLAMAV_MANIFEST_FILE` to the
absolute paths of the source directory and manifest. These paths must be
readable by the initializer running as UID 100 and GID 101 inside the
container. Do not use synthetic signature fixtures for a real deployment.

The database initializer runs without network access, validates the manifest
and file digests, and imports the files into the named scanner volume. It can
repeat with identical files. It refuses unlisted or conflicting existing files
instead of overwriting them.

The digest verifies that the files match the supplied manifest; it does not
establish their provenance or freshness. ClamAV must successfully load the
database before its health check passes. Monitor signature currency and
perform approved updates outside this offline import path. A missing, invalid
or unreadable database prevents scanner readiness and therefore document
worker startup. The overlay mounts both paths read-only; import and scanner
startup perform the remaining checks.

The scanner runs with its timezone set to UTC. The document and security
workers check the loaded database timestamp before every scan and fail closed
if it is missing, malformed, more than five minutes in the future, or older
than `OC_CLAMAV_MAX_SIGNATURE_AGE_SECONDS`. The default and maximum are
604800 seconds (seven days); set a lower positive integer for a stricter
policy. This is an age limit, not proof that the database is the latest
available release. Keep host clocks synchronized and monitor update age.

## Rotate the signature volume

Prepare an approved replacement source and matching manifest before the
current set expires. Use a new Docker volume for the replacement; retain the
current volume for rollback. The following override selects an explicitly
created external volume for all services using the scanner database:

```yaml
# beta-clamav-volume.override.yml
volumes:
  oc_beta_clamav_database:
    external: true
    name: ${OC_BETA_CLAMAV_VOLUME_NAME:?Set a unique existing volume name}
```

Set `OC_BETA_CLAMAV_VOLUME_NAME` to a unique name, verify that it does not
already exist, and create it with `docker volume create`. Point the beta
environment file at the replacement source and manifest. Use the same project
name and Compose files as the deployment, adding this override last. Because
the base file builds the OpenConnect images locally, build them first; `run`
does not build. For a Meta deployment that includes
`docker-compose-beta-meta.yml`, the initializer commands are:

```sh
docker compose --env-file <env-file> -f docker-compose-beta.yml -f docker-compose-beta-meta.yml -f beta-clamav-volume.override.yml build
docker compose --env-file <env-file> -f docker-compose-beta.yml -f docker-compose-beta-meta.yml -f beta-clamav-volume.override.yml run --rm --no-deps document-volume-init
docker compose --env-file <env-file> -f docker-compose-beta.yml -f docker-compose-beta-meta.yml -f beta-clamav-volume.override.yml run --rm --no-deps clamav-database-init
```

Run the database initializer a second time to verify the same set can be
reused. These commands also mount the existing document model and socket
volumes; the volume initializer refuses unexpected populated ownership. Do not
replace or delete those volumes to bypass a failure.

During an approved maintenance window, recreate only `clamav` with the same
Compose files and override:

```sh
docker compose --env-file <env-file> -f docker-compose-beta.yml -f docker-compose-beta-meta.yml -f beta-clamav-volume.override.yml up -d --no-deps --force-recreate --wait clamav
```

Verify its health and the security and document workers' readiness and scanning
behavior. Scans can be unavailable during the
restart and must fail closed. Keep the prior volume and prior manifest until
the replacement is verified. To roll back, select the prior volume in the
override and recreate `clamav` again; an expired prior set will still fail the
workers' freshness checks. Retire volumes only under the deployment's backup
and retention policy.
