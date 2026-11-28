#!/bin/sh
# OpenConnect Production Beta — Preflight Configuration Validator
# Validates release environment configuration without ever printing secret values.
# Usage: ./scripts/beta/preflight.sh --env-file .env.beta [--skip-file-checks]
set -eu

ENV_FILE=""
SKIP_FILE_CHECKS=0

while [ "$#" -gt 0 ]; do
    case "$1" in
        --env-file)
            shift
            [ "$#" -gt 0 ] || { echo "preflight: --env-file requires a path" >&2; exit 2; }
            ENV_FILE="$1"
            ;;
        --skip-file-checks)
            SKIP_FILE_CHECKS=1
            ;;
        -h|--help)
            echo "Usage: $0 --env-file PATH [--skip-file-checks]"
            exit 0
            ;;
        *)
            echo "preflight: unknown argument: $1" >&2
            exit 2
            ;;
    esac
    shift
done

if [ -z "$ENV_FILE" ]; then
    echo "preflight: --env-file PATH is required" >&2
    exit 2
fi

if [ ! -r "$ENV_FILE" ]; then
    echo "preflight: env file is missing or unreadable: $ENV_FILE" >&2
    exit 1
fi

FAILURES=0

fail() {
    echo "FAIL: $1" >&2
    FAILURES=$((FAILURES + 1))
}

# Parse KEY=VALUE lines from ENV_FILE safely without executing arbitrary shell code.
get_var() {
    key="$1"
    awk -v k="$key" '
        /^[[:space:]]*#/ || /^[[:space:]]*$/ { next }
        {
            line = $0
            sub(/^[[:space:]]*export[[:space:]]+/, "", line)
            idx = index(line, "=")
            if (idx == 0) next
            name = substr(line, 1, idx - 1)
            gsub(/^[[:space:]]+|[[:space:]]+$/, "", name)
            if (name != k) next
            val = substr(line, idx + 1)
            sub(/\r$/, "", val)
            if ((substr(val, 1, 1) == "\"" && substr(val, length(val), 1) == "\"") ||
                (substr(val, 1, 1) == "\047" && substr(val, length(val), 1) == "\047")) {
                val = substr(val, 2, length(val) - 2)
            }
            found = val
        }
        END { printf "%s", found }
    ' "$ENV_FILE"
}

is_placeholder() {
    val_lc="$(printf '%s' "$1" | tr '[:upper:]' '[:lower:]')"
    case "$val_lc" in
        ""|*changeme*|*change-me*|*replace-me*|*replace_me*|*placeholder*|*example*|*dummy*|*test-only*|*do-not-use*|*dev_password*|*dev-password*|*password123*|*secret123*|*todo*|*fixme*|*your_*|*"<"*">"* )
            return 0
            ;;
    esac
    return 1
}

require_nonempty() {
    key="$1"
    val="$(get_var "$key")"
    if [ -z "$val" ]; then
        fail "$key must be set and non-empty"
    fi
}

require_secret() {
    key="$1"
    val="$(get_var "$key")"
    if [ -z "$val" ]; then
        fail "$key (secret) must be set"
        return
    fi
    if is_placeholder "$val"; then
        fail "$key (secret) contains a forbidden placeholder or development value"
        return
    fi
    if [ "${#val}" -lt 12 ]; then
        fail "$key (secret) must be at least 12 characters"
    fi
}

require_sha256() {
    key="$1"
    val="$(get_var "$key")"
    if [ -z "$val" ]; then
        fail "$key (sha256 digest) must be set and non-empty"
        return
    fi
    if ! printf '%s' "$val" | grep -Eq '^(sha256:)?[0-9a-fA-F]{64}$'; then
        fail "$key must be a valid 64-hex SHA-256 digest"
    elif printf '%s' "$val" | grep -Eiq '^(sha256:)?0{64}$'; then
        fail "$key must not be an all-zero digest"
    fi
}

require_true() {
    key="$1"
    val="$(get_var "$key" | tr '[:upper:]' '[:lower:]')"
    if [ "$val" != "true" ] && [ "$val" != "1" ]; then
        fail "$key must be enabled (true) for Production Beta"
    fi
}

forbid_value_ci() {
    key="$1"
    forbidden="$2"
    val="$(get_var "$key" | tr '[:upper:]' '[:lower:]')"
    if [ "$val" = "$forbidden" ]; then
        fail "$key must not be set to '$forbidden' in Production Beta"
    fi
}

# 1. Environment & forbidden test/fake settings
forbid_value_ci "OC_TEST_MODE" "true"
forbid_value_ci "OC_TEST_MODE" "1"
forbid_value_ci "OPENCONNECT_FAKE_ENGINE" "1"
forbid_value_ci "OPENCONNECT_FAKE_ENGINE" "true"
forbid_value_ci "ASPNETCORE_ENVIRONMENT" "development"
forbid_value_ci "OC_ENVIRONMENT" "development"
forbid_value_ci "OC_WORKER_ENGINE" "fake"
forbid_value_ci "OC_WORKER_ENGINE" "local-fake"
forbid_value_ci "OC_BETA_TRANSCRIPTION_BACKEND" "local-fake"
forbid_value_ci "OC_BETA_TRANSCRIPTION_BACKEND" "fake"

require_nonempty "OC_BETA_TRANSCRIPTION_BACKEND"
require_nonempty "OC_BETA_IMAGE_TAG"
require_nonempty "OC_BETA_PUBLIC_HOST"

# 2. Required credentials & secrets (never echo values)
require_secret "POSTGRES_PASSWORD"
require_secret "NATS_APP_PASSWORD"
require_secret "NATS_BOOTSTRAP_PASSWORD"
require_secret "OC_MINIO_ROOT_PASSWORD"
require_secret "OC_STORAGE_BOOTSTRAP_SECRET_KEY"
require_secret "OPENCONNECT_WORKER_TOKEN"
require_secret "OPENCONNECT_WORKER_SIGNING_KEY"
require_secret "OPENCONNECT_SCAN_TOKEN"
require_secret "LIVEUI_WORKER_TOKEN"
require_secret "CLOUD_OIDC_CLIENT_SECRET"

require_nonempty "POSTGRES_USER"
require_nonempty "NATS_APP_USER"
require_nonempty "NATS_BOOTSTRAP_USER"
require_nonempty "OC_MINIO_ROOT_USER"
require_nonempty "OC_STORAGE_BOOTSTRAP_ACCESS_KEY"
require_nonempty "CLOUD_OIDC_AUTHORITY"
require_nonempty "CLOUD_OIDC_CLIENT_ID"

# 3. Required capabilities must be enabled
require_true "CLOUD_OIDC_ENABLED"
require_true "CLOUD_GATEWAY_TRUST_ENABLED"
require_true "CLOUD_WORKER_TRUST_ENABLED"
require_true "CLOUD_HOST_PRIVACY_TRUST_ENABLED"
require_true "CLOUD_INFERENCE_EXECUTION_ENABLED"
require_true "CLOUD_LIVEUI_EXECUTION_ENABLED"
require_true "CLOUD_VOICE_EXECUTION_ENABLED"
require_true "OC_SECURITY_RULES_ENABLED"
require_true "OC_SECURITY_MALWARE_ENABLED"
require_true "OC_IMESSAGING_ENABLED"
require_true "OC_DOCUMENT_ENABLED"

# 4. Separate certificate fingerprints for GatewayTrust, WorkerTrust, and HostPrivacyTrust
require_sha256 "CLOUD_GATEWAY_TRUST_CERT_SHA256"
require_sha256 "CLOUD_WORKER_TRUST_CERT_SHA256"
require_sha256 "CLOUD_HOST_PRIVACY_CERT_SHA256"

gw_fp="$(get_var "CLOUD_GATEWAY_TRUST_CERT_SHA256" | tr '[:upper:]' '[:lower:]' | sed 's/^sha256://')"
wk_fp="$(get_var "CLOUD_WORKER_TRUST_CERT_SHA256" | tr '[:upper:]' '[:lower:]' | sed 's/^sha256://')"
hp_fp="$(get_var "CLOUD_HOST_PRIVACY_CERT_SHA256" | tr '[:upper:]' '[:lower:]' | sed 's/^sha256://')"
if [ -n "$gw_fp" ] && [ "$gw_fp" = "$wk_fp" ]; then
    fail "CLOUD_GATEWAY_TRUST_CERT_SHA256 must be distinct from worker trust certificate"
fi
if [ -n "$hp_fp" ] && { [ "$hp_fp" = "$gw_fp" ] || [ "$hp_fp" = "$wk_fp" ]; }; then
    fail "CLOUD_HOST_PRIVACY_CERT_SHA256 must be distinct from gateway and worker trust certificates"
fi

# 5. Pinned model revisions and non-empty SHA-256 digests
require_nonempty "CLOUD_INFERENCE_MODEL_ID"
require_nonempty "CLOUD_INFERENCE_MODEL_REVISION"
require_sha256 "CLOUD_INFERENCE_MODEL_DIGEST"
require_true "CLOUD_INFERENCE_MODEL_LICENSE_ACCEPTED"
require_true "CLOUD_INFERENCE_MODEL_ARTIFACT_REVIEWED"

require_nonempty "CLOUD_LIVEUI_MODEL_ID"
require_nonempty "CLOUD_LIVEUI_MODEL_REVISION"
require_sha256 "CLOUD_LIVEUI_MODEL_SHA256"
require_true "CLOUD_LIVEUI_MODEL_LICENSE_ACCEPTED"
require_true "CLOUD_LIVEUI_MODEL_ARTIFACT_REVIEWED"

require_nonempty "OC_KOKORO_MODEL_REVISION"
require_sha256 "OC_KOKORO_MODEL_DIGEST"
require_nonempty "OC_TRANSCRIPTION_MODEL_REVISION"
require_sha256 "OC_TRANSCRIPTION_MODEL_DIGEST"
require_nonempty "OC_SECURITY_MODEL_REVISION"
require_sha256 "OC_SECURITY_MODEL_DIGEST"
require_nonempty "OC_DOCUMENT_MODEL_REVISION"
require_sha256 "OC_DOCUMENT_MODEL_DIGEST"

# 6. Reasoning provider prerequisite
require_nonempty "OPENCONNECT_REASONING_ENDPOINT"
require_nonempty "OPENCONNECT_REASONING_MODEL"
require_secret "OPENCONNECT_REASONING_API_KEY"

# 7. Secret/TLS mount directories (unless skipped for offline env-only tests)
if [ "$SKIP_FILE_CHECKS" -eq 0 ]; then
    for dir_var in \
        OC_BETA_EDGE_TLS_DIR \
        OC_BETA_WORKER_TLS_DIR \
        CLOUD_GATEWAY_SECRETS_DIR \
        CLOUD_INFERENCE_WORKER_SECRETS_DIR \
        CLOUD_LIVEUI_WORKER_SECRETS_DIR; do
        dir_val="$(get_var "$dir_var")"
        if [ -z "$dir_val" ]; then
            fail "$dir_var must be set"
        elif [ ! -d "$dir_val" ]; then
            fail "$dir_var directory does not exist: $dir_val"
        fi
    done
fi

if [ "$FAILURES" -gt 0 ]; then
    echo "preflight: FAILED with $FAILURES error(s)." >&2
    exit 1
fi

echo "preflight: OK (all Production Beta configuration checks passed)."
exit 0
