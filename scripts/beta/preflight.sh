#!/bin/sh
# OpenConnect Production Beta â€” Preflight Configuration Validator
# Validates release environment configuration without ever printing secret values.
# Usage: ./scripts/beta/preflight.sh --env-file .env.beta [--skip-file-checks] [--meta-overlay]
set -eu

ENV_FILE=""
SKIP_FILE_CHECKS=0
META_OVERLAY=0

while [ "$#" -gt 0 ]; do
    case "$1" in
        --env-file)
            shift
            [ "$#" -gt 0 ] || { echo "preflight: --env-file requires a path" >&2; exit 2; }
            ENV_FILE="$1"
            ;;
        --meta-overlay)
            META_OVERLAY=1
            ;;
        --skip-file-checks)
            SKIP_FILE_CHECKS=1
            ;;
        -h|--help)
            echo "Usage: $0 --env-file PATH [--skip-file-checks] [--meta-overlay]"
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
    val="$(get_var "$key")"
    if [ "$val" != "true" ]; then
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
if [ "$(get_var OC_BETA_TRANSCRIPTION_BACKEND)" != "local-model" ]; then
    fail "OC_BETA_TRANSCRIPTION_BACKEND must be local-model for voice output inspection"
fi
require_nonempty "OC_TRANSCRIPTION_MODEL"
require_sha256 "OC_TRANSCRIPTION_MODEL_FINGERPRINT"
if ! printf '%s' "$(get_var OC_TRANSCRIPTION_MODEL_FINGERPRINT)" | grep -Eq '^[0-9a-f]{64}$'; then
    fail "OC_TRANSCRIPTION_MODEL_FINGERPRINT must be an unprefixed lowercase SHA-256 digest"
fi
for limit in TRANSCRIPTION_MAX_AUDIO_BYTES:5760044 TRANSCRIPTION_MAX_DURATION_MS:120000; do
    limit_key="${limit%%:*}"
    minimum="${limit#*:}"
    value="$(get_var "$limit_key")"
    if ! printf '%s' "$value" | grep -Eq '^[1-9][0-9]{0,8}$' || [ "$value" -lt "$minimum" ]; then
        fail "$limit_key must be an integer of at least $minimum for voice output inspection"
    fi
done
require_nonempty "OC_BETA_IMAGE_TAG"
require_nonempty "OC_BETA_PUBLIC_HOST"
require_nonempty "OC_BETA_PRIVATE_SUBNET"
require_nonempty "OC_BETA_PRIVATE_DYNAMIC_RANGE"
require_nonempty "OC_BETA_WAF_PRIVATE_IP"
private_subnet="$(get_var "OC_BETA_PRIVATE_SUBNET")"
dynamic_range="$(get_var "OC_BETA_PRIVATE_DYNAMIC_RANGE")"
waf_address="$(get_var "OC_BETA_WAF_PRIVATE_IP")"
if ! awk -v subnet="$private_subnet" -v dynamic="$dynamic_range" -v address="$waf_address" '
    function ipv4(value, parts, n, i, total) {
        if (split(value, parts, ".") != 4) return -1
        total = 0
        for (i = 1; i <= 4; i++) {
            if (parts[i] !~ /^[0-9]+$/ || length(parts[i]) > 3 ||
                (length(parts[i]) > 1 && substr(parts[i], 1, 1) == "0")) return -1
            n = parts[i] + 0
            if (n > 255) return -1
            total = total * 256 + n
        }
        return total
    }
    BEGIN {
        if (split(subnet, cidr, "/") != 2 || cidr[2] !~ /^[0-9]+$/) exit 1
        prefix = cidr[2] + 0
        if (prefix < 16 || prefix > 28) exit 1
        net = ipv4(cidr[1]); host = ipv4(address)
        if (net < 0 || host < 0) exit 1
        split(cidr[1], octets, ".")
        if (!(octets[1] == 10 || (octets[1] == 172 && octets[2] >= 16 && octets[2] <= 31) ||
              (octets[1] == 192 && octets[2] == 168))) exit 1
        size = 2 ^ (32 - prefix)
        if (net != int(net / size) * size || host <= net + 1 || host >= net + size - 1) exit 1
        if (split(dynamic, dynamic_cidr, "/") != 2 || dynamic_cidr[2] !~ /^[0-9]+$/) exit 1
        dynamic_prefix = dynamic_cidr[2] + 0
        if (dynamic_prefix <= prefix || dynamic_prefix > 26) exit 1
        dynamic_net = ipv4(dynamic_cidr[1]); dynamic_size = 2 ^ (32 - dynamic_prefix)
        if (dynamic_net < net || dynamic_net + dynamic_size > net + size ||
            dynamic_net != int(dynamic_net / dynamic_size) * dynamic_size ||
            (host >= dynamic_net && host < dynamic_net + dynamic_size)) exit 1
    }
'; then
    fail "The private subnet, dynamic range and WAF address must be valid, non-overlapping private IPv4 allocations"
fi
supervisor_tenant="$(get_var "OC_BETA_OUTBOX_SUPERVISOR_TENANT")"
if ! printf '%s' "$supervisor_tenant" | grep -Eq '^[0-7][0-9A-HJKMNP-TV-Z]{25}$' || [ "$supervisor_tenant" = "00000000000000000000000000" ]; then
    fail "OC_BETA_OUTBOX_SUPERVISOR_TENANT must be a nonzero canonical ULID"
fi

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
require_secret "CLOUD_HOST_PRIVACY_PFX_PASSWORD"

require_nonempty "POSTGRES_USER"
cloud_database="$(get_var POSTGRES_CLOUD_DB)"
app_database="$(get_var POSTGRES_APP_DB)"
[ -n "$cloud_database" ] || cloud_database="openconnect_cloud"
[ -n "$app_database" ] || app_database="openconnect_app"
for database in "$cloud_database" "$app_database"; do
    if ! printf '%s' "$database" | LC_ALL=C grep -Eq '^[a-z_][a-z0-9_]{0,62}$'; then
        fail "Cloud and application database names must be lowercase PostgreSQL identifiers"
    fi
done
if [ "$cloud_database" = "$app_database" ]; then
    fail "Cloud and application database names must be distinct"
fi
require_nonempty "NATS_APP_USER"
require_nonempty "NATS_BOOTSTRAP_USER"
require_nonempty "OC_MINIO_ROOT_USER"
require_nonempty "OC_STORAGE_BOOTSTRAP_ACCESS_KEY"
require_nonempty "CLOUD_OIDC_AUTHORITY"
require_nonempty "CLOUD_OIDC_CLIENT_ID"
require_nonempty "CLOUD_FINGERPRINT_ACTIVE_KEY_ID"
if ! printf '%s' "$(get_var CLOUD_FINGERPRINT_ACTIVE_KEY_ID)" | grep -Eq '^[A-Za-z0-9_-]{1,64}$'; then
    fail "CLOUD_FINGERPRINT_ACTIVE_KEY_ID must be a valid key identifier"
fi

# 3. Required capabilities must be enabled
require_true "CLOUD_OIDC_ENABLED"
require_true "CLOUD_GATEWAY_TRUST_ENABLED"
require_true "CLOUD_WORKER_TRUST_ENABLED"
require_true "CLOUD_HOST_PRIVACY_TRUST_ENABLED"
require_true "CLOUD_INFERENCE_EXECUTION_ENABLED"
require_true "CLOUD_LIVEUI_EXECUTION_ENABLED"
require_true "CLOUD_LIVEUI_METERED_ENABLED"
require_true "CLOUD_VOICE_EXECUTION_ENABLED"
require_true "OC_SECURITY_RULES_ENABLED"
require_true "OC_SECURITY_MALWARE_ENABLED"
require_true "OC_IMESSAGING_ENABLED"
require_true "OC_DOCUMENT_ENABLED"
require_true "OC_KOKORO_CLOUD_CONSUMPTION_ENABLED"

# Deployment IDs identify registered Cloud deployments and must match the gateway contract.
seen_deployments=" "
for key in CLOUD_INFERENCE_DEPLOYMENT_ID CLOUD_LIVEUI_DEPLOYMENT_ID CLOUD_VOICE_DEPLOYMENT_ID; do
    deployment="$(get_var "$key" | tr '[:upper:]' '[:lower:]')"
    if ! printf '%s' "$deployment" | grep -Eq '^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$' || [ "$deployment" = "00000000-0000-0000-0000-000000000000" ]; then
        fail "$key must be a nonzero deployment GUID"
    fi
    case "$seen_deployments" in
        *" $deployment "*) fail "deployment GUIDs must be distinct across worker roles" ;;
    esac
    seen_deployments="$seen_deployments$deployment "
done

# 4. Trust pins must match the .NET parser and identify distinct service roles.
for key in CLOUD_GATEWAY_TRUST_CERT_SHA256 CLOUD_INFERENCE_WORKER_CERT_SHA256 CLOUD_LIVEUI_WORKER_CERT_SHA256 CLOUD_VOICE_WORKER_CERT_SHA256 CLOUD_HOST_PRIVACY_CERT_SHA256; do
    pin="$(get_var "$key")"
    if ! printf '%s' "$pin" | grep -Eq '^[0-9a-fA-F]{64}$' || printf '%s' "$pin" | grep -Eq '^0{64}$'; then
        fail "$key must be a nonzero 64-hex SHA-256 certificate fingerprint"
    fi
done
seen_pins=" "
for key in CLOUD_GATEWAY_TRUST_CERT_SHA256 CLOUD_INFERENCE_WORKER_CERT_SHA256 CLOUD_LIVEUI_WORKER_CERT_SHA256 CLOUD_VOICE_WORKER_CERT_SHA256 CLOUD_HOST_PRIVACY_CERT_SHA256; do
    pin="$(get_var "$key" | tr '[:upper:]' '[:lower:]')"
    [ -n "$pin" ] || continue
    case "$seen_pins" in
        *" $pin "*) fail "certificate fingerprints must be distinct across service roles" ;;
    esac
    seen_pins="$seen_pins$pin "
done

# 5. Pinned model revisions and non-empty SHA-256 digests
require_nonempty "CLOUD_INFERENCE_MODEL_ID"
inference_provider="$(get_var CLOUD_INFERENCE_PROVIDER)"
inference_provider="${inference_provider:-local-gguf}"
require_nonempty "CLOUD_INFERENCE_MODEL_REVISION"
if [ "$inference_provider" = "meta-model-api" ] && [ "$META_OVERLAY" -eq 1 ]; then
    case "$(get_var CLOUD_INFERENCE_MODEL_ID)" in
        muse-spark-1.3|muse-spark-1.3-contributor) ;;
        *) fail "Meta model ID must be an approved Muse Spark 1.3 model" ;;
    esac
    [ "$(get_var CLOUD_INFERENCE_CONTRACT_VERSION)" = "meta-contract-v1" ] || fail "Meta contract version must be meta-contract-v1"
    for key in OC_BETA_META_CONTRACT_FILE OC_BETA_META_API_KEY_FILE OC_BETA_META_PROXY_TOKEN_FILE; do
        require_nonempty "$key"
    done
elif [ "$inference_provider" = "local-gguf" ] && [ "$META_OVERLAY" -eq 0 ]; then
    [ "$(get_var CLOUD_INFERENCE_MODEL_FORMAT)" = "chatml" ] || fail "CLOUD_INFERENCE_MODEL_FORMAT must be chatml"
    [ "$(get_var CLOUD_INFERENCE_MODEL_PATH)" = "/models/inference.gguf" ] || fail "CLOUD_INFERENCE_MODEL_PATH must match the shared /models/inference.gguf import path"
else
    fail "CLOUD_INFERENCE_PROVIDER and --meta-overlay must select the same supported provider"
fi
require_true "CLOUD_INFERENCE_TOKENIZER_ENABLED"
# Validate settings used by the selected inference provider and the LiveUI worker.
numeric_settings="CLOUD_LIVEUI_MODEL_CONTEXT_TOKENS:256:32768:2048"
if [ "$inference_provider" = "local-gguf" ]; then
    numeric_settings="$numeric_settings CLOUD_INFERENCE_MODEL_CONTEXT_TOKENS:512:8192:4096 CLOUD_INFERENCE_MODEL_THREADS:1:16:4"
fi
for setting in $numeric_settings; do
    key="${setting%%:*}"
    rest="${setting#*:}"
    minimum="${rest%%:*}"
    rest="${rest#*:}"
    maximum="${rest%%:*}"
    fallback="${rest#*:}"
    value="$(get_var "$key")"
    [ -n "$value" ] || value="$fallback"
    if ! printf '%s' "$value" | grep -Eq '^[1-9][0-9]{0,4}$' || [ "$value" -lt "$minimum" ] || [ "$value" -gt "$maximum" ]; then
        fail "$key must be an integer between $minimum and $maximum"
    fi
done
require_sha256 "CLOUD_INFERENCE_MODEL_DIGEST"
if ! printf '%s' "$(get_var CLOUD_INFERENCE_MODEL_DIGEST)" | grep -Eq '^sha256:[0-9a-f]{64}$'; then
    fail "CLOUD_INFERENCE_MODEL_DIGEST must use canonical sha256: lowercase format"
fi
if [ "$inference_provider" = "local-gguf" ]; then
    require_true "CLOUD_INFERENCE_MODEL_LICENSE_ACCEPTED"
    require_true "CLOUD_INFERENCE_MODEL_ARTIFACT_REVIEWED"
fi

require_nonempty "CLOUD_LIVEUI_MODEL_ID"
require_nonempty "CLOUD_LIVEUI_MODEL_REVISION"
require_sha256 "CLOUD_LIVEUI_MODEL_SHA256"
if ! printf '%s' "$(get_var CLOUD_LIVEUI_MODEL_REVISION)" | grep -Eq '^[0-9a-f]{40}$'; then
    fail "CLOUD_LIVEUI_MODEL_REVISION must be a 40-character lowercase commit hash"
fi
if ! printf '%s' "$(get_var CLOUD_LIVEUI_MODEL_SHA256)" | grep -Eq '^[0-9a-f]{64}$'; then
    fail "CLOUD_LIVEUI_MODEL_SHA256 must be an unprefixed lowercase SHA-256 digest"
fi
require_true "CLOUD_LIVEUI_MODEL_LICENSE_ACCEPTED"
require_true "CLOUD_LIVEUI_MODEL_ARTIFACT_REVIEWED"

require_nonempty "OC_KOKORO_MODEL_REVISION"
require_sha256 "OC_KOKORO_MODEL_DIGEST"
if [ "$(get_var OC_KOKORO_MODEL)" != "hexgrad/Kokoro-82M" ] || [ "$(get_var OC_KOKORO_MODEL_DIGEST)" != "sha256:496dba118d1a58f5f3db2efc88dbdc216e0483fc89fe6e47ee1f2c53f18ad1e4" ]; then
    fail "Kokoro model ID and digest must match the pinned worker runtime"
fi
if ! printf '%s' "$(get_var OC_KOKORO_MODEL_DIGEST)" | grep -Eq '^sha256:[0-9a-f]{64}$'; then
    fail "OC_KOKORO_MODEL_DIGEST must use canonical sha256: lowercase format"
fi
require_nonempty "OC_TRANSCRIPTION_MODEL_REVISION"
if ! printf '%s' "$(get_var OC_TRANSCRIPTION_MODEL_REVISION)" | grep -Eq '^([0-9a-f]{40}|[0-9a-f]{64})$'; then
    fail "OC_TRANSCRIPTION_MODEL_REVISION must be a lowercase immutable commit or digest"
fi
require_sha256 "OC_TRANSCRIPTION_MODEL_DIGEST"
require_nonempty "OC_DOCUMENT_MODEL_REVISION"
require_sha256 "OC_DOCUMENT_MODEL_DIGEST"
require_nonempty "OC_BETA_CLAMAV_SOURCE_DIR"
require_nonempty "OC_BETA_CLAMAV_MANIFEST_FILE"
clamav_max_age="$(get_var OC_CLAMAV_MAX_SIGNATURE_AGE_SECONDS)"
clamav_max_age="${clamav_max_age:-604800}"
if ! printf '%s' "$clamav_max_age" | grep -Eq '^[1-9][0-9]{0,5}$' || [ "$clamav_max_age" -gt 604800 ]; then
    fail "OC_CLAMAV_MAX_SIGNATURE_AGE_SECONDS must be an integer from 1 to 604800"
fi

# 6. Reasoning provider prerequisite
require_nonempty "OPENCONNECT_REASONING_ENDPOINT"
require_nonempty "OPENCONNECT_REASONING_MODEL"

# 7. Secret/TLS mount directories (unless skipped for offline env-only tests)
if [ "$SKIP_FILE_CHECKS" -eq 0 ]; then
    for dir_var in \
        OC_BETA_EDGE_TLS_DIR \
        OC_BETA_WORKER_TLS_DIR \
        OC_BETA_DOCS_WORKER_TLS_DIR \
        OC_BETA_APP_WORKER_TLS_DIR \
        OC_BETA_HOST_PRIVACY_SECRETS_DIR \
        OC_BETA_APP_KEY_CERT_DIR \
        CLOUD_GATEWAY_SECRETS_DIR \
        CLOUD_INFERENCE_WORKER_SECRETS_DIR \
        CLOUD_LIVEUI_WORKER_SECRETS_DIR \
        CLOUD_VOICE_WORKER_SECRETS_DIR; do
        dir_val="$(get_var "$dir_var")"
        if [ -z "$dir_val" ]; then
            fail "$dir_var must be set"
        elif [ ! -d "$dir_val" ]; then
            fail "$dir_var directory does not exist: $dir_val"
        fi
    done
    catalog_manifest="$(get_var OC_BETA_CATALOG_MANIFEST_FILE)"
    if [ -z "$catalog_manifest" ] || [ ! -r "$catalog_manifest" ] || [ ! -s "$catalog_manifest" ] || [ ! -f "$catalog_manifest" ]; then
        fail "OC_BETA_CATALOG_MANIFEST_FILE must identify a readable, non-empty deployment manifest"
    fi
    security_source="$(get_var OC_BETA_SECURITY_SOURCE_DIR)"
    if [ -z "$security_source" ] || [ ! -d "$security_source" ]; then
        fail "OC_BETA_SECURITY_SOURCE_DIR must identify a local security bundle directory"
    fi
    clamav_source="$(get_var OC_BETA_CLAMAV_SOURCE_DIR)"
    clamav_manifest="$(get_var OC_BETA_CLAMAV_MANIFEST_FILE)"
    if [ -z "$clamav_source" ] || [ ! -d "$clamav_source" ]; then
        fail "OC_BETA_CLAMAV_SOURCE_DIR must identify a local signature directory"
    fi
    if [ -z "$clamav_manifest" ] || [ ! -f "$clamav_manifest" ] || [ ! -r "$clamav_manifest" ] || [ ! -s "$clamav_manifest" ]; then
        fail "OC_BETA_CLAMAV_MANIFEST_FILE must identify a readable, non-empty manifest"
    fi
    document_mode="$(get_var OC_DOCUMENT_PROVISIONING_MODE)"
    document_mode="${document_mode:-first-start-if-missing}"
    case "$document_mode" in
        first-start-if-missing|verify-existing-only) ;;
        operator-import)
            document_source="$(get_var OC_BETA_DOCUMENT_SOURCE_DIR)"
            document_config="$(get_var OC_BETA_DOCUMENT_SERVE_CONFIG)"
            if [ -z "$document_source" ] || [ ! -d "$document_source" ]; then
                fail "OC_BETA_DOCUMENT_SOURCE_DIR must identify a local OCR asset directory"
            fi
            if [ -z "$document_config" ] || [ ! -r "$document_config" ] || [ ! -s "$document_config" ]; then
                fail "OC_BETA_DOCUMENT_SERVE_CONFIG must identify a readable, non-empty configuration"
            fi
            ;;
        *) fail "OC_DOCUMENT_PROVISIONING_MODE is invalid" ;;
    esac
    liveui_mode="$(get_var OC_BETA_LIVEUI_PROVISIONING_MODE)"
    liveui_mode="${liveui_mode:-first-start-if-missing}"
    case "$liveui_mode" in
        first-start-if-missing|verify-existing-only) ;;
        operator-import)
            liveui_source="$(get_var OC_BETA_LIVEUI_SOURCE_FILE)"
            if [ -z "$liveui_source" ] || [ ! -r "$liveui_source" ] || [ ! -s "$liveui_source" ] || [ ! -f "$liveui_source" ]; then
                fail "OC_BETA_LIVEUI_SOURCE_FILE must identify a readable, non-empty local model file"
            fi
            ;;
        *) fail "OC_BETA_LIVEUI_PROVISIONING_MODE is invalid" ;;
    esac
    if [ "$inference_provider" = "local-gguf" ]; then
        inference_source="$(get_var OC_BETA_INFERENCE_SOURCE_FILE)"
        if [ -z "$inference_source" ] || [ ! -r "$inference_source" ] || [ ! -s "$inference_source" ] || [ ! -f "$inference_source" ]; then
            fail "OC_BETA_INFERENCE_SOURCE_FILE must identify a readable, non-empty local model file"
        fi
    elif [ "$inference_provider" = "meta-model-api" ] && [ "$META_OVERLAY" -eq 1 ]; then
        if ! command -v python3 >/dev/null 2>&1; then
            fail "python3 is required to validate Meta provider inputs"
        elif ! python3 "$(dirname "$0")/validate_meta_inputs.py" "$(get_var OC_BETA_META_CONTRACT_FILE)" "$(get_var OC_BETA_META_API_KEY_FILE)" "$(get_var OC_BETA_META_PROXY_TOKEN_FILE)" "$(get_var CLOUD_INFERENCE_MODEL_REVISION)" "$(get_var CLOUD_INFERENCE_MODEL_DIGEST)" "$(get_var CLOUD_INFERENCE_MODEL_ID)"; then
            fail "Meta provider contract or secret files are invalid"
        fi
    fi
    kokoro_mode="$(get_var OC_BETA_KOKORO_PROVISIONING_MODE)"
    kokoro_mode="${kokoro_mode:-first-start-if-missing}"
    case "$kokoro_mode" in
        first-start-if-missing|verify-existing-only) ;;
        operator-import)
            kokoro_source="$(get_var OC_BETA_KOKORO_SOURCE_DIR)"
            if [ -z "$kokoro_source" ] || [ ! -d "$kokoro_source" ]; then
                fail "OC_BETA_KOKORO_SOURCE_DIR must identify a local model asset directory"
            fi
            ;;
        *) fail "OC_BETA_KOKORO_PROVISIONING_MODE is invalid" ;;
    esac
    transcription_source="$(get_var OC_BETA_TRANSCRIPTION_SOURCE_DIR)"
    transcription_manifest="$(get_var OC_BETA_TRANSCRIPTION_MANIFEST_FILE)"
    if [ -z "$transcription_source" ] || [ ! -d "$transcription_source" ]; then
        fail "OC_BETA_TRANSCRIPTION_SOURCE_DIR must identify a local model asset directory"
    fi
    if [ -z "$transcription_manifest" ] || [ ! -r "$transcription_manifest" ] || [ ! -s "$transcription_manifest" ]; then
        fail "OC_BETA_TRANSCRIPTION_MANIFEST_FILE must identify a readable, non-empty manifest"
    fi
    # Compare configured trust pins with the exact client certificates mounted by Compose.
    if ! command -v openssl >/dev/null 2>&1; then
        fail "openssl is required to validate mounted client certificate fingerprints"
    else
        edge_dir="$(get_var OC_BETA_EDGE_TLS_DIR)"
        edge_host="$(get_var OC_BETA_PUBLIC_HOST)"
        edge_cert_pub="$(openssl x509 -in "$edge_dir/server.crt" -pubkey -noout 2>/dev/null || :)"
        edge_key_pub="$(openssl pkey -in "$edge_dir/server.key" -pubout 2>/dev/null || :)"
        if [ -z "$edge_cert_pub" ] || [ "$edge_cert_pub" != "$edge_key_pub" ]; then
            fail "OC_BETA_EDGE_TLS_DIR server certificate and private key do not match"
        fi
        if ! openssl x509 -in "$edge_dir/server.crt" -noout -checkend 0 >/dev/null 2>&1; then
            fail "OC_BETA_EDGE_TLS_DIR server certificate is invalid or expired"
        fi
        valid_ipv4="$(printf '%s\n' "$edge_host" | awk -F. 'NF == 4 { for (i = 1; i <= 4; i++) if ($i !~ /^[0-9]+$/ || $i > 255) exit; print "yes" }')"
        if [ "$valid_ipv4" = "yes" ]; then
            edge_host_check="-checkip"
            edge_expected="IP $edge_host does match certificate"
        else
            edge_host_check="-checkhost"
            edge_expected="Hostname $edge_host does match certificate"
        fi
        edge_host_result="$(openssl x509 -in "$edge_dir/server.crt" -noout "$edge_host_check" "$edge_host" 2>/dev/null || :)"
        if [ "$edge_host_result" != "$edge_expected" ]; then
            fail "OC_BETA_EDGE_TLS_DIR server certificate does not match OC_BETA_PUBLIC_HOST"
        fi
        for binding in \
            CLOUD_GATEWAY_SECRETS_DIR:CLOUD_GATEWAY_TRUST_CERT_SHA256:gateway-client.crt \
            CLOUD_INFERENCE_WORKER_SECRETS_DIR:CLOUD_INFERENCE_WORKER_CERT_SHA256:authority-client.crt \
            CLOUD_LIVEUI_WORKER_SECRETS_DIR:CLOUD_LIVEUI_WORKER_CERT_SHA256:authority-client.crt \
            CLOUD_VOICE_WORKER_SECRETS_DIR:CLOUD_VOICE_WORKER_CERT_SHA256:authority-client.crt; do
            dir_key="${binding%%:*}"
            rest="${binding#*:}"
            pin_key="${rest%%:*}"
            cert_name="${rest#*:}"
            cert_dir="$(get_var "$dir_key")"
            if [ -z "$cert_dir" ] || [ ! -r "$cert_dir/$cert_name" ]; then
                fail "$dir_key must contain readable $cert_name"
                continue
            fi
            fingerprint="$(openssl x509 -in "$cert_dir/$cert_name" -noout -fingerprint -sha256 2>/dev/null || :)"
            fingerprint="$(printf '%s' "${fingerprint#*=}" | tr -d ':' | tr '[:upper:]' '[:lower:]')"
            expected="$(get_var "$pin_key" | tr '[:upper:]' '[:lower:]')"
            if [ -z "$fingerprint" ] || [ "$fingerprint" != "$expected" ]; then
                fail "$pin_key does not match the mounted $cert_name certificate"
            fi
        done
        # Health checks use their own client identity and validate the worker DNS name.
        gateway_secrets="$(get_var CLOUD_GATEWAY_SECRETS_DIR)"
        docs_tls_dir="$(get_var OC_BETA_DOCS_TLS_DIR)"
        docs_cert="$(OC_BETA_DOCS_PFX_PASSWORD="$(get_var CLOUD_DOCS_TLS_CERTIFICATE_PASSWORD)" openssl pkcs12 -in "$docs_tls_dir/server.pfx" -clcerts -nokeys -passin env:OC_BETA_DOCS_PFX_PASSWORD 2>/dev/null || :)"
        docs_cert_pub="$(printf '%s\n' "$docs_cert" | openssl x509 -pubkey -noout 2>/dev/null || :)"
        docs_key_pub="$(OC_BETA_DOCS_PFX_PASSWORD="$(get_var CLOUD_DOCS_TLS_CERTIFICATE_PASSWORD)" openssl pkcs12 -in "$docs_tls_dir/server.pfx" -nocerts -nodes -passin env:OC_BETA_DOCS_PFX_PASSWORD 2>/dev/null | openssl pkey -pubout 2>/dev/null || :)"
        if [ -z "$docs_cert_pub" ] || [ "$docs_cert_pub" != "$docs_key_pub" ]; then
            fail "OC_BETA_DOCS_TLS_DIR must contain a readable server.pfx matching CLOUD_DOCS_TLS_CERTIFICATE_PASSWORD"
        else
            for authority_dir_key in CLOUD_GATEWAY_SECRETS_DIR CLOUD_INFERENCE_WORKER_SECRETS_DIR CLOUD_LIVEUI_WORKER_SECRETS_DIR CLOUD_VOICE_WORKER_SECRETS_DIR; do
                authority_dir="$(get_var "$authority_dir_key")"
                if ! printf '%s\n' "$docs_cert" | openssl verify -purpose sslserver -verify_hostname documentation-site -CAfile "$authority_dir/authority-ca.crt" >/dev/null 2>&1; then
                    fail "$authority_dir_key authority-ca.crt does not trust documentation-site"
                fi
            done
        fi
        for authority_dir_key in CLOUD_INFERENCE_WORKER_SECRETS_DIR CLOUD_LIVEUI_WORKER_SECRETS_DIR CLOUD_VOICE_WORKER_SECRETS_DIR; do
            authority_dir="$(get_var "$authority_dir_key")"
            authority_cert_pub="$(openssl x509 -in "$authority_dir/authority-client.crt" -pubkey -noout 2>/dev/null || :)"
            authority_key_pub="$(openssl pkey -in "$authority_dir/authority-client.key" -pubout 2>/dev/null || :)"
            if [ -z "$authority_cert_pub" ] || [ "$authority_cert_pub" != "$authority_key_pub" ]; then
                fail "$authority_dir_key authority client certificate and private key do not match"
            fi
        done
        gateway_cert_pub="$(openssl x509 -in "$gateway_secrets/gateway-client.crt" -pubkey -noout 2>/dev/null || :)"
        gateway_key_pub="$(openssl pkey -in "$gateway_secrets/gateway-client.key" -pubout 2>/dev/null || :)"
        if [ -z "$gateway_cert_pub" ] || [ "$gateway_cert_pub" != "$gateway_key_pub" ]; then
            fail "CLOUD_GATEWAY_SECRETS_DIR gateway client certificate and private key do not match"
        fi
        worker_tls_dir="$(get_var OC_BETA_WORKER_TLS_DIR)"
        worker_tls_cert_pub="$(openssl x509 -in "$worker_tls_dir/server.crt" -pubkey -noout 2>/dev/null || :)"
        worker_tls_key_pub="$(openssl pkey -in "$worker_tls_dir/server.key" -pubout 2>/dev/null || :)"
        if [ -z "$worker_tls_cert_pub" ] || [ "$worker_tls_cert_pub" != "$worker_tls_key_pub" ]; then
            fail "OC_BETA_WORKER_TLS_DIR server certificate and private key do not match"
        fi
        if ! openssl verify -purpose sslserver -verify_hostname worker-tls -CAfile "$worker_tls_dir/ca.crt" "$worker_tls_dir/server.crt" >/dev/null 2>&1; then
            fail "OC_BETA_WORKER_TLS_DIR ca.crt does not trust the worker-tls server certificate"
        fi
        if ! openssl verify -purpose sslserver -verify_hostname worker-tls -CAfile "$gateway_secrets/worker-tls-ca.crt" "$worker_tls_dir/server.crt" >/dev/null 2>&1; then
            fail "CLOUD_GATEWAY_SECRETS_DIR worker-tls-ca.crt does not trust the worker-tls server certificate"
        fi
        if ! openssl verify -purpose sslclient -CAfile "$worker_tls_dir/client-ca.crt" "$gateway_secrets/gateway-client.crt" >/dev/null 2>&1; then
            fail "OC_BETA_WORKER_TLS_DIR does not trust the gateway client certificate"
        fi
        docs_worker_dir="$(get_var OC_BETA_DOCS_WORKER_TLS_DIR)"
        docs_worker_cert_pub="$(openssl x509 -in "$docs_worker_dir/client.crt" -pubkey -noout 2>/dev/null || :)"
        docs_worker_key_pub="$(openssl pkey -in "$docs_worker_dir/client.key" -pubout 2>/dev/null || :)"
        if [ -z "$docs_worker_cert_pub" ] || [ "$docs_worker_cert_pub" != "$docs_worker_key_pub" ]; then
            fail "OC_BETA_DOCS_WORKER_TLS_DIR client certificate and private key do not match"
        fi
        if ! openssl verify -purpose sslclient -CAfile "$worker_tls_dir/client-ca.crt" "$docs_worker_dir/client.crt" >/dev/null 2>&1; then
            fail "OC_BETA_WORKER_TLS_DIR does not trust the documentation client certificate"
        fi
        if ! openssl verify -purpose sslserver -verify_hostname worker-tls -CAfile "$docs_worker_dir/ca.crt" "$worker_tls_dir/server.crt" >/dev/null 2>&1; then
            fail "OC_BETA_DOCS_WORKER_TLS_DIR ca.crt does not trust the worker-tls server certificate"
        fi
        app_worker_dir="$(get_var OC_BETA_APP_WORKER_TLS_DIR)"
        app_worker_cert_pub="$(openssl x509 -in "$app_worker_dir/client.crt" -pubkey -noout 2>/dev/null || :)"
        app_worker_key_pub="$(openssl pkey -in "$app_worker_dir/client.key" -pubout 2>/dev/null || :)"
        if [ -z "$app_worker_cert_pub" ] || [ "$app_worker_cert_pub" != "$app_worker_key_pub" ]; then
            fail "OC_BETA_APP_WORKER_TLS_DIR client certificate and private key do not match"
        fi
        if [ -n "$docs_worker_cert_pub" ] && [ -n "$app_worker_cert_pub" ] && [ -n "$gateway_cert_pub" ] &&
           { [ "$docs_worker_cert_pub" = "$app_worker_cert_pub" ] || [ "$docs_worker_cert_pub" = "$gateway_cert_pub" ] || [ "$app_worker_cert_pub" = "$gateway_cert_pub" ]; }; then
            fail "gateway, documentation, and application worker clients must use distinct certificate keys"
        fi
        if ! openssl verify -purpose sslclient -CAfile "$worker_tls_dir/client-ca.crt" "$app_worker_dir/client.crt" >/dev/null 2>&1; then
            fail "OC_BETA_WORKER_TLS_DIR does not trust the application client certificate"
        fi
        if ! openssl verify -purpose sslserver -verify_hostname worker-tls -CAfile "$app_worker_dir/ca.crt" "$worker_tls_dir/server.crt" >/dev/null 2>&1; then
            fail "OC_BETA_APP_WORKER_TLS_DIR ca.crt does not trust the worker-tls server certificate"
        fi
        for binding in CLOUD_INFERENCE_WORKER_SECRETS_DIR:worker-inference:inference-ca.crt CLOUD_LIVEUI_WORKER_SECRETS_DIR:worker-liveui:liveui-ca.crt; do
            dir_key="${binding%%:*}"
            rest="${binding#*:}"
            worker_name="${rest%%:*}"
            gateway_ca="${rest#*:}"
            worker_dir="$(get_var "$dir_key")"
            files_ready=1
            for name in server.crt server.key server-ca.crt gateway-client-ca.crt health-client.crt health-client.key; do
                if [ -z "$worker_dir" ] || [ ! -r "$worker_dir/$name" ] || [ ! -s "$worker_dir/$name" ]; then
                    fail "$dir_key must contain readable, non-empty $name"
                    files_ready=0
                fi
            done
            if [ "$files_ready" -eq 1 ]; then
                if ! openssl verify -purpose sslserver -verify_hostname "$worker_name" -CAfile "$worker_dir/server-ca.crt" "$worker_dir/server.crt" >/dev/null 2>&1; then
                    fail "$dir_key server certificate is not trusted for $worker_name"
                fi
                if [ -z "$gateway_secrets" ] || ! openssl verify -purpose sslserver -verify_hostname "$worker_name" -CAfile "$gateway_secrets/$gateway_ca" "$worker_dir/server.crt" >/dev/null 2>&1; then
                    fail "CLOUD_GATEWAY_SECRETS_DIR $gateway_ca does not trust $worker_name"
                fi
                if ! openssl verify -purpose sslclient -CAfile "$worker_dir/gateway-client-ca.crt" "$worker_dir/health-client.crt" >/dev/null 2>&1; then
                    fail "$dir_key health client certificate is not trusted by the worker"
                fi
                if ! openssl verify -purpose sslclient -CAfile "$worker_dir/gateway-client-ca.crt" "$gateway_secrets/gateway-client.crt" >/dev/null 2>&1; then
                    fail "$dir_key does not trust the gateway client certificate"
                fi
                for pair in server health-client; do
                    cert_pub="$(openssl x509 -in "$worker_dir/$pair.crt" -pubkey -noout 2>/dev/null || :)"
                    key_pub="$(openssl pkey -in "$worker_dir/$pair.key" -pubout 2>/dev/null || :)"
                    if [ -z "$cert_pub" ] || [ "$cert_pub" != "$key_pub" ]; then
                        fail "$dir_key $pair certificate and private key do not match"
                    fi
                done
            fi
        done
        privacy_dir="$(get_var "OC_BETA_HOST_PRIVACY_SECRETS_DIR")"
        if [ -z "$privacy_dir" ] || [ ! -r "$privacy_dir/client.pfx" ]; then
            fail "OC_BETA_HOST_PRIVACY_SECRETS_DIR must contain readable client.pfx"
        else
            # Supply the password via the child environment, never the process arguments.
            privacy_cert="$(OC_BETA_PFX_PASSWORD="$(get_var "CLOUD_HOST_PRIVACY_PFX_PASSWORD")" openssl pkcs12 -in "$privacy_dir/client.pfx" -clcerts -nokeys -passin env:OC_BETA_PFX_PASSWORD 2>/dev/null || :)"
            cert_count="$(printf '%s\n' "$privacy_cert" | grep -c '^-----BEGIN CERTIFICATE-----$' || :)"
            privacy_fingerprint="$(printf '%s\n' "$privacy_cert" | openssl x509 -noout -fingerprint -sha256 2>/dev/null || :)"
            privacy_fingerprint="$(printf '%s' "${privacy_fingerprint#*=}" | tr -d ':' | tr '[:upper:]' '[:lower:]')"
            expected="$(get_var "CLOUD_HOST_PRIVACY_CERT_SHA256" | tr '[:upper:]' '[:lower:]')"
            if [ "$cert_count" != "1" ] || [ -z "$privacy_fingerprint" ] || [ "$privacy_fingerprint" != "$expected" ]; then
                fail "CLOUD_HOST_PRIVACY_CERT_SHA256 does not match a readable client.pfx certificate"
            fi
        fi
    fi
    gateway_dir="$(get_var "CLOUD_GATEWAY_SECRETS_DIR")"
    if [ -n "$gateway_dir" ] && [ -d "$gateway_dir" ]; then
        fingerprint_file="$gateway_dir/fingerprint-keys.json"
        fingerprint_valid=1
        if [ ! -f "$fingerprint_file" ] || [ ! -r "$fingerprint_file" ] || [ ! -s "$fingerprint_file" ]; then
            fingerprint_valid=0
        elif ! command -v openssl >/dev/null 2>&1; then
            fingerprint_valid=0
        elif [ "$(wc -c < "$fingerprint_file")" -gt 4096 ] || ! awk -v active="$(get_var CLOUD_FINGERPRINT_ACTIVE_KEY_ID)" '
            { sub(/\r$/, ""); if (split($0, part, ":") != 2 || length(part[1]) < 1 || length(part[1]) > 64 ||
                  part[1] !~ /^[A-Za-z0-9_-]+$/ || part[2] !~ /^[A-Za-z0-9+\/]+={0,2}$/ || seen[part[1]]++) exit 1;
              if (part[1] == active) found = 1 }
            END { if (NR < 1 || NR > 16 || !found) exit 1 }
        ' "$fingerprint_file"; then
            fingerprint_valid=0
        else
            while IFS= read -r entry || [ -n "$entry" ]; do
                entry="$(printf '%s' "$entry" | tr -d '\r')"
                encoded="${entry#*:}"
                canonical="$(printf '%s' "$encoded" | openssl base64 -d -A 2>/dev/null | openssl base64 -A 2>/dev/null)"
                decoded_length="$(printf '%s' "$encoded" | openssl base64 -d -A 2>/dev/null | wc -c | tr -d '[:space:]')"
                if [ "$canonical" != "$encoded" ] || [ "$decoded_length" -lt 32 ] || [ "$decoded_length" -gt 64 ]; then
                    fingerprint_valid=0
                fi
            done < "$fingerprint_file"
        fi
        if [ "$fingerprint_valid" -ne 1 ]; then
            fail "CLOUD_GATEWAY_SECRETS_DIR fingerprint key file is invalid or lacks the active key"
        fi
        for token_file in kokoro-worker-token transcription-worker-token; do
            if [ ! -r "$gateway_dir/$token_file" ] || [ ! -s "$gateway_dir/$token_file" ]; then
                fail "CLOUD_GATEWAY_SECRETS_DIR must contain readable, non-empty $token_file"
            elif [ "$(cat "$gateway_dir/$token_file")" != "$(get_var OPENCONNECT_WORKER_TOKEN)" ]; then
                fail "$token_file must match OPENCONNECT_WORKER_TOKEN"
            fi
        done
    fi
    # The gateway and worker must read the same single-line bearer token.
    for binding in CLOUD_INFERENCE_WORKER_SECRETS_DIR:inference-worker-token CLOUD_LIVEUI_WORKER_SECRETS_DIR:liveui-worker-token; do
        worker_key="${binding%%:*}"
        token_name="${binding#*:}"
        worker_dir="$(get_var "$worker_key")"
        gateway_file="$gateway_dir/$token_name"
        worker_file="$worker_dir/worker-token"
        valid_tokens=1
        for file in "$gateway_file" "$worker_file"; do
            if [ ! -r "$file" ] || ! LC_ALL=C awk 'NR == 1 { sub(/\r$/, ""); if ($0 !~ /^[!-~]+$/ || length($0) < 12 || length($0) > 512) exit 1 } END { if (NR != 1) exit 1 }' "$file"; then
                valid_tokens=0
            fi
        done
        if [ "$valid_tokens" -ne 1 ]; then
            fail "$worker_key and CLOUD_GATEWAY_SECRETS_DIR must contain valid single-line worker tokens"
        else
            gateway_token="$(awk '{ sub(/\r$/, ""); printf "%s", $0 }' "$gateway_file")"
            worker_token="$(awk '{ sub(/\r$/, ""); printf "%s", $0 }' "$worker_file")"
            if [ "$gateway_token" != "$worker_token" ]; then
                fail "$token_name must match $worker_key worker-token"
            fi
        fi
    done
    app_key_dir="$(get_var "OC_BETA_APP_KEY_CERT_DIR")"
    if [ -n "$app_key_dir" ] && [ -d "$app_key_dir" ]; then
        for name in certificate.pfx password identity-signing-key reasoning-api-key; do
            if [ ! -r "$app_key_dir/$name" ] || [ ! -s "$app_key_dir/$name" ]; then
                fail "OC_BETA_APP_KEY_CERT_DIR must contain readable, non-empty $name"
            fi
        done
        if [ -r "$app_key_dir/reasoning-api-key" ] && [ -s "$app_key_dir/reasoning-api-key" ]; then
            reasoning_key="$(cat "$app_key_dir/reasoning-api-key")"
            if [ "${#reasoning_key}" -lt 12 ] || is_placeholder "$reasoning_key" || printf '%s' "$reasoning_key" | LC_ALL=C grep -q '[[:space:][:cntrl:]]'; then
                fail "reasoning API key must be non-placeholder, at least 12 characters, and contain no whitespace"
            fi
        fi
        if [ -r "$app_key_dir/identity-signing-key" ] && [ -s "$app_key_dir/identity-signing-key" ]; then
            identity_key="$(cat "$app_key_dir/identity-signing-key")"
            identity_key_bytes="$(printf '%s' "$identity_key" | LC_ALL=C wc -c | tr -d ' ')"
            if [ "$identity_key_bytes" -lt 32 ] || is_placeholder "$identity_key"; then
                fail "identity signing key must be non-placeholder and at least 32 bytes"
            fi
            if [ "$identity_key" = "$(get_var "OPENCONNECT_WORKER_SIGNING_KEY")" ]; then
                fail "identity and worker signing keys must be distinct"
            fi
        fi
        previous_path="$(get_var "OC_BETA_APP_KEY_PREVIOUS_CERTIFICATES_PATH")"
        if [ -n "$previous_path" ]; then
            if [ "$previous_path" != "/run/openconnect-app-key/previous" ] || [ ! -d "$app_key_dir/previous" ]; then
                fail "previous key certificates must be mounted from OC_BETA_APP_KEY_CERT_DIR/previous"
            else
                found_previous=0
                for cert in "$app_key_dir"/previous/*.pfx; do
                    [ -f "$cert" ] || continue
                    found_previous=1
                    if [ ! -r "$cert" ] || [ ! -s "$cert" ] || [ ! -r "$cert.password" ] || [ ! -s "$cert.password" ]; then
                        fail "each previous key certificate requires a readable, non-empty .pfx.password file"
                    fi
                done
                [ "$found_previous" -eq 1 ] || fail "previous key certificate directory must not be empty"
            fi
        fi
    fi
fi

if [ "$FAILURES" -gt 0 ]; then
    echo "preflight: FAILED with $FAILURES error(s)." >&2
    exit 1
fi

if [ "$SKIP_FILE_CHECKS" -eq 1 ]; then
    echo "preflight: OK (file checks skipped; not a deployment readiness result)."
else
    echo "preflight: OK (configuration checks passed; runtime and provider verification are still required)."
fi
exit 0
