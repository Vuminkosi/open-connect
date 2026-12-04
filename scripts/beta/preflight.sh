#!/bin/sh
# OpenConnect Production Beta - Preflight Configuration Validator
# Validates the docker-compose-beta.yml deployment environment without ever
# printing secret values. The enforced contract is docker-compose-beta-prod.yml
# plus the local-build inputs: OC_BETA_IMAGE_TAG selects the locally built images,
# and OC_BETA_RELEASE_INFERENCE_IMAGE_DIGEST, OC_BETA_RELEASE_LIVEUI_IMAGE_DIGEST
# and OC_BETA_RELEASE_VOICE_IMAGE_DIGEST bind the generated deployment catalog to
# those images. A rendered production release bundle substitutes the digests
# itself, so only a local build must supply them.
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
# Unquoted values follow the Compose dotenv rules: surrounding whitespace is trimmed
# and ` #` starts a trailing comment, while a `#` that is not preceded by a space is
# part of the value. Quoted values keep their contents, including spaces and hashes.
get_var() {
    key="$1"
    awk -v k="$key" '
        function trim(value) {
            sub(/^[ \t]+/, "", value)
            sub(/[ \t]+$/, "", value)
            return value
        }
        function strip_comment(value,    i, count, char, quote) {
            sub(/^[ \t]+/, "", value)
            count = length(value)
            quote = ""
            for (i = 1; i <= count; i++) {
                char = substr(value, i, 1)
                if (quote != "") {
                    if (char == quote) quote = ""
                    continue
                }
                if (char == "\"" || char == "\047") { quote = char; continue }
                if (char == "#" && i > 1 && substr(value, i - 1, 1) == " ") {
                    return substr(value, 1, i - 2)
                }
            }
            return value
        }
        /^[[:space:]]*#/ || /^[[:space:]]*$/ { next }
        {
            line = $0
            sub(/\r$/, "", line)
            sub(/^[[:space:]]*export[[:space:]]+/, "", line)
            idx = index(line, "=")
            if (idx == 0) next
            name = substr(line, 1, idx - 1)
            gsub(/^[[:space:]]+|[[:space:]]+$/, "", name)
            if (name != k) next
            val = trim(strip_comment(substr(line, idx + 1)))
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

# Enabled capabilities and operator acknowledgements must be the exact literal
# `true`; a falsy or placeholder value is a runtime failure, not a configuration pass.
require_true() {
    key="$1"
    val="$(get_var "$key")"
    if [ -z "$val" ]; then
        fail "$key must be set to true"
    elif [ "$val" != "true" ]; then
        fail "$key must be exactly true"
    fi
}

# Release image digests bind the generated deployment catalog to exact images.
# Compose interpolates them as empty (`${NAME:-}`) and a rendered production
# release bundle substitutes them, so a local build must supply them explicitly.
# The catalog initializer rejects an empty, non-canonical, or all-zero digest.
ALL_ZERO_DIGEST="sha256:0000000000000000000000000000000000000000000000000000000000000000"

require_digest() {
    key="$1"
    val="$(get_var "$key")"
    if [ -z "$val" ]; then
        fail "$key must be set and non-empty"
        return
    fi
    if ! printf '%s' "$val" | grep -Eq '^sha256:[0-9a-f]{64}$'; then
        fail "$key must be a canonical sha256:<64 lowercase hex> digest"
        return
    fi
    if [ "$val" = "$ALL_ZERO_DIGEST" ]; then
        fail "$key must not be an all-zero digest"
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

# 1. Required deployment values
require_nonempty "OC_BETA_PUBLIC_HOST"
public_host="$(get_var "OC_BETA_PUBLIC_HOST")"
if [ -n "$public_host" ]; then
    public_host_lc="$(printf '%s' "$public_host" | tr '[:upper:]' '[:lower:]')"
    if ! printf '%s' "$public_host_lc" | grep -Eq '^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?(\.[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?)*\.[a-z]{2,63}$'; then
        fail "OC_BETA_PUBLIC_HOST must be a DNS name without a scheme, port, or path"
    fi
fi

require_nonempty "OC_BETA_IMAGE_TAG"
image_tag="$(get_var "OC_BETA_IMAGE_TAG")"
if [ -n "$image_tag" ] && ! printf '%s' "$image_tag" | grep -Eq '^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}$'; then
    fail "OC_BETA_IMAGE_TAG must be a valid container image tag"
fi

# Release image digests for the generated deployment catalog. The catalog
# initializer rejects an empty, non-canonical, or all-zero digest, which would stop
# the stack at `catalog-manifest-init`; require valid values for a local build.
require_digest "OC_BETA_RELEASE_INFERENCE_IMAGE_DIGEST"
require_digest "OC_BETA_RELEASE_LIVEUI_IMAGE_DIGEST"
require_digest "OC_BETA_RELEASE_VOICE_IMAGE_DIGEST"

# 2. Required identity provider configuration (never echo values)
require_nonempty "CLOUD_OIDC_AUTHORITY"
require_nonempty "CLOUD_OIDC_CLIENT_ID"
require_secret "CLOUD_OIDC_CLIENT_SECRET"

# The compose contract interpolates these with `:?`, and the LiveUI worker refuses
# to serve a model whose licence was not accepted and whose artifact was not reviewed.
# LiveUI execution is enabled by default, so only the exact literal `true` may pass.
require_true "CLOUD_LIVEUI_MODEL_LICENSE_ACCEPTED"
require_true "CLOUD_LIVEUI_MODEL_ARTIFACT_REVIEWED"

# 3. Exactly one Meta credential source: inline API key or mounted key file.
meta_key="$(get_var "OpenConnect__ApiKey")"
meta_key_file="$(get_var "OC_BETA_META_API_KEY_FILE")"
if [ -n "$meta_key" ] && [ -n "$meta_key_file" ]; then
    fail "Set only one Meta credential source: OpenConnect__ApiKey or OC_BETA_META_API_KEY_FILE"
elif [ -z "$meta_key" ] && [ -z "$meta_key_file" ]; then
    fail "Set exactly one Meta credential source: OpenConnect__ApiKey or OC_BETA_META_API_KEY_FILE"
elif [ -n "$meta_key" ] && is_placeholder "$meta_key"; then
    fail "OpenConnect__ApiKey contains a forbidden placeholder or development value"
fi

# The worker's own validation (bootstrap_meta_key) rejects any byte outside
# printable ASCII, so a whitespace-only or non-printable inline key would satisfy
# the source rule and then fail at `meta-key-init`. `get_var` trims unquoted
# surrounding whitespace; quoted padding is preserved by both Compose and `get_var`
# and must fail here exactly as the worker rejects it. Never echo the value.
if [ -n "$meta_key" ]; then
    if [ "${#meta_key}" -gt 4096 ] || ! printf '%s' "$meta_key" | LC_ALL=C grep -Eq '^[!-~]+$'; then
        fail "OpenConnect__ApiKey must be a printable ASCII API key of 1 to 4096 characters"
    fi
fi

# 4. Optional edge topology and privacy values, validated only when set.
for port_key in OC_BETA_HTTP_PORT OC_BETA_HTTPS_PORT; do
    port_value="$(get_var "$port_key")"
    [ -n "$port_value" ] || continue
    if ! printf '%s' "$port_value" | grep -Eq '^[1-9][0-9]{0,4}$' || [ "$port_value" -gt 65535 ]; then
        fail "$port_key must be an integer between 1 and 65535"
    fi
done
http_port="$(get_var "OC_BETA_HTTP_PORT")"
https_port="$(get_var "OC_BETA_HTTPS_PORT")"
[ -n "$http_port" ] || http_port=80
[ -n "$https_port" ] || https_port=443
if [ "$http_port" = "$https_port" ]; then
    fail "OC_BETA_HTTP_PORT and OC_BETA_HTTPS_PORT must differ"
fi

privacy_mode="$(get_var "OC_BETA_PRIVACY_MODE")"
case "$privacy_mode" in
    ""|strict-local|local-only|policy-controlled|disabled) ;;
    *) fail "OC_BETA_PRIVACY_MODE must be strict-local, local-only, policy-controlled, or disabled" ;;
esac

clamav_max_age="$(get_var "OC_CLAMAV_MAX_SIGNATURE_AGE_SECONDS")"
clamav_max_age="${clamav_max_age:-604800}"
if ! printf '%s' "$clamav_max_age" | grep -Eq '^[1-9][0-9]{0,5}$' || [ "$clamav_max_age" -gt 604800 ]; then
    fail "OC_CLAMAV_MAX_SIGNATURE_AGE_SECONDS must be an integer from 1 to 604800"
fi

previous_certificates_path="$(get_var "OC_BETA_APP_KEY_PREVIOUS_CERTIFICATES_PATH")"
if [ -n "$previous_certificates_path" ]; then
    case "$previous_certificates_path" in
        /*) ;;
        *) fail "OC_BETA_APP_KEY_PREVIOUS_CERTIFICATES_PATH must be an absolute container path when set" ;;
    esac
fi

# 5. Optional host paths are validated only when configured; the stack defaults
# them to generated credentials or /dev/null. Never treat /dev/null as a failure.
# OC_BETA_EDGE_TLS_DIR is an import directory: its server.crt and server.key are
# validated (chain, expiry, key match) by bootstrap_acme/bootstrap_public_certificate
# at startup, so preflight only checks that the directory exists.
if [ "$SKIP_FILE_CHECKS" -eq 0 ]; then
    if [ -n "$meta_key_file" ]; then
        if [ ! -f "$meta_key_file" ] || [ ! -r "$meta_key_file" ] || [ ! -s "$meta_key_file" ]; then
            fail "OC_BETA_META_API_KEY_FILE must identify a readable, non-empty API key file"
        fi
    fi
    for dir_var in \
        OC_BETA_EDGE_TLS_DIR \
        OC_BETA_APP_KEY_CERT_DIR \
        OC_BETA_IMESSAGING_SECRETS_DIR \
        CLOUD_GATEWAY_SECRETS_DIR \
        CLOUD_INFERENCE_WORKER_SECRETS_DIR \
        CLOUD_LIVEUI_WORKER_SECRETS_DIR \
        OC_BETA_TRANSCRIPTION_SOURCE_DIR; do
        dir_value="$(get_var "$dir_var")"
        [ -n "$dir_value" ] || continue
        case "$dir_value" in
            /dev/null) continue ;;
        esac
        if [ ! -d "$dir_value" ]; then
            fail "$dir_var must identify an existing directory when set"
        fi
    done
    for file_var in OC_BETA_INFERENCE_SOURCE_FILE OC_BETA_TRANSCRIPTION_MANIFEST_FILE; do
        file_value="$(get_var "$file_var")"
        [ -n "$file_value" ] || continue
        case "$file_value" in
            /dev/null) continue ;;
        esac
        if [ ! -f "$file_value" ] || [ ! -r "$file_value" ] || [ ! -s "$file_value" ]; then
            fail "$file_var must identify a readable, non-empty file when set"
        fi
    done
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
