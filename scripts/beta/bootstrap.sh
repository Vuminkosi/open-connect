#!/bin/sh
# OpenConnect Production Beta — Idempotent Infrastructure Bootstrap
# Bootstraps NATS JetStream streams/consumers, object storage buckets, databases,
# and capability catalog prerequisites without overwriting existing tenant choices
# or minting universal tenant access.
#
# Usage: ./scripts/beta/bootstrap.sh [--mode all|broker|storage|database|catalog]
set -eu

MODE="all"

while [ "$#" -gt 0 ]; do
    case "$1" in
        --mode)
            shift
            [ "$#" -gt 0 ] || { echo "bootstrap: --mode requires a value" >&2; exit 2; }
            MODE="$1"
            ;;
        -h|--help)
            echo "Usage: $0 [--mode all|broker|storage|database|catalog]"
            exit 0
            ;;
        *)
            echo "bootstrap: unknown argument: $1" >&2
            exit 2
            ;;
    esac
    shift
done

ensure_nats_stream() {
    stream="$1"
    subjects="$2"
    max_msgs="$3"
    max_bytes="$4"
    max_age="$5"

    if nats --server "$NATS_URL" --user "$NATS_BOOTSTRAP_USER" --password "$NATS_BOOTSTRAP_PASSWORD" \
        stream info "$stream" >/dev/null 2>&1; then
        case "$max_age" in
            7d) max_age_ns=604800000000000 ;;
            30d) max_age_ns=2592000000000000 ;;
            *) echo "bootstrap[broker]: unsupported stream age" >&2; return 1 ;;
        esac
        if ! nats --server "$NATS_URL" --user "$NATS_BOOTSTRAP_USER" --password "$NATS_BOOTSTRAP_PASSWORD" \
            stream info "$stream" --json | jq -e --arg subjects "$subjects" --argjson messages "$max_msgs" \
                --argjson bytes "$max_bytes" --argjson age "$max_age_ns" '
                .config | (.subjects | sort) == ($subjects | split(",") | sort) and
                .retention == "limits" and .storage == "file" and .discard == "old" and
                .max_msgs == $messages and .max_bytes == $bytes and .max_age == $age and
                .num_replicas == 1 and .duplicate_window == 120000000000
            ' >/dev/null; then
            echo "bootstrap[broker]: existing stream $stream has incompatible settings; retained data was not changed" >&2
            return 1
        fi
    else
        nats --server "$NATS_URL" --user "$NATS_BOOTSTRAP_USER" --password "$NATS_BOOTSTRAP_PASSWORD" \
            stream add "$stream" \
            --subjects "$subjects" \
            --storage file \
            --retention limits \
            --discard old \
            --max-msgs "$max_msgs" \
            --max-bytes "$max_bytes" \
            --max-age "$max_age" \
            --dupe-window 2m \
            --replicas 1 \
            --defaults >/dev/null
    fi
}

bootstrap_broker() {
    : "${NATS_URL:?NATS_URL is required}"
    : "${NATS_BOOTSTRAP_USER:?NATS_BOOTSTRAP_USER is required}"
    if [ -n "${NATS_BOOTSTRAP_PASSWORD_FILE:-}" ]; then
        [ -r "$NATS_BOOTSTRAP_PASSWORD_FILE" ] || { echo "bootstrap[broker]: nats_credential_unavailable" >&2; return 1; }
        NATS_BOOTSTRAP_PASSWORD="$(cat "$NATS_BOOTSTRAP_PASSWORD_FILE")"
    fi
    : "${NATS_BOOTSTRAP_PASSWORD:?NATS_BOOTSTRAP_PASSWORD is required}"

    echo "bootstrap[broker]: ensuring JetStream streams on $NATS_URL..."
    ensure_nats_stream "${NATS_NOTIFICATION_STREAM:-OC_NOTIFICATIONS}" "${NATS_NOTIFICATION_SUBJECT:-oc.v1.notifications.inapp}" 100000 268435456 7d
    ensure_nats_stream "${NATS_INGESTION_STREAM:-OC_INGESTION}" "${NATS_INGESTION_SUBJECT:-oc.v1.ingestion.>}" 100000 536870912 7d
    ensure_nats_stream "${NATS_MESSAGING_STREAM:-OC_MESSAGING}" "${NATS_MESSAGING_SUBJECT:-oc.v1.messaging.durable.>}" 500000 1073741824 30d
    ensure_nats_stream "${NATS_DEAD_LETTER_STREAM:-OC_DEAD_LETTER}" "${NATS_DEAD_LETTER_SUBJECT:-oc.v1.dlq.>}" 100000 268435456 30d
    echo "bootstrap[broker]: JetStream streams verified."
}

bootstrap_storage() {
    : "${OC_STORAGE_BOOTSTRAP_ENDPOINT:?OC_STORAGE_BOOTSTRAP_ENDPOINT is required}"
    : "${OC_STORAGE_BOOTSTRAP_ACCESS_KEY:?OC_STORAGE_BOOTSTRAP_ACCESS_KEY is required}"
    : "${OC_STORAGE_BOOTSTRAP_SECRET_KEY:?OC_STORAGE_BOOTSTRAP_SECRET_KEY is required}"

    echo "bootstrap[storage]: ensuring private document quarantine and result buckets..."
    for bucket in "${OC_DOCUMENT_QUARANTINE_BUCKET:-openconnect-documents-quarantine}" "${OC_DOCUMENT_RESULTS_BUCKET:-openconnect-documents-results}"; do
        OC_STORAGE_BOOTSTRAP_BUCKET="$bucket" python -m openconnect_knowledge.storage_init
    done
    echo "bootstrap[storage]: buckets verified."
}

bootstrap_database() {
    : "${POSTGRES_HOST:=postgres}"
    : "${POSTGRES_PORT:=5432}"
    : "${POSTGRES_USER:?POSTGRES_USER is required}"
    if [ -n "${POSTGRES_PASSWORD_FILE:-}" ]; then
        [ -r "$POSTGRES_PASSWORD_FILE" ] || { echo "bootstrap[database]: postgres_credential_unavailable" >&2; return 1; }
        POSTGRES_PASSWORD="$(cat "$POSTGRES_PASSWORD_FILE")"
    fi
    : "${POSTGRES_PASSWORD:?POSTGRES_PASSWORD is required}"
    : "${POSTGRES_CLOUD_DB:=openconnect_cloud}"
    : "${POSTGRES_APP_DB:=openconnect_app}"

    for name in "$POSTGRES_CLOUD_DB" "$POSTGRES_APP_DB"; do
        if ! printf '%s' "$name" | LC_ALL=C grep -Eq '^[a-z_][a-z0-9_]{0,62}$'; then
            echo "bootstrap[database]: invalid database name" >&2
            return 1
        fi
    done
    if [ "$POSTGRES_CLOUD_DB" = "$POSTGRES_APP_DB" ]; then
        echo "bootstrap[database]: Cloud and application databases must be distinct" >&2
        return 1
    fi

    echo "bootstrap[database]: verifying logical databases..."
    PGPASSWORD="$POSTGRES_PASSWORD" psql -h "$POSTGRES_HOST" -p "$POSTGRES_PORT" -U "$POSTGRES_USER" -d postgres \
        -v ON_ERROR_STOP=1 -v cloud_db="$POSTGRES_CLOUD_DB" -v app_db="$POSTGRES_APP_DB" <<'SQL'
SELECT pg_advisory_lock(7354762018132);
SELECT format('CREATE DATABASE %I', :'cloud_db')
WHERE NOT EXISTS (SELECT FROM pg_database WHERE datname = :'cloud_db')\gexec
SELECT format('CREATE DATABASE %I', :'app_db')
WHERE NOT EXISTS (SELECT FROM pg_database WHERE datname = :'app_db')\gexec
SELECT pg_advisory_unlock(7354762018132);
SQL
    echo "bootstrap[database]: logical databases verified."
}

validate_catalog() {
    : "${OC_BETA_DOCS_DLL:=/app/OpenConnect.Docs.dll}"
    if ! command -v dotnet >/dev/null 2>&1 || [ ! -r "$OC_BETA_DOCS_DLL" ]; then
        echo "bootstrap[catalog]: the published documentation host and dotnet are required." >&2
        return 1
    fi
    : "${OC_BETA_CATALOG_MANIFEST_PATH:?OC_BETA_CATALOG_MANIFEST_PATH is required}"
    dotnet "$OC_BETA_DOCS_DLL" "${1:---validate-beta-catalog}"
}

bootstrap_catalog() {
    validate_catalog
    : "${ConnectionStrings__CloudControlPlane:?Cloud database connection is required}"
    dotnet "$OC_BETA_DOCS_DLL" --bootstrap-beta-catalog
    echo "bootstrap[catalog]: deployment inventory verified."
}

case "$MODE" in
    broker)   bootstrap_broker ;;
    storage)  bootstrap_storage ;;
    database) bootstrap_database ;;
    catalog)  bootstrap_catalog ;;
    all)
        # Validate required local tools and catalog configuration before mutations.
        : "${ConnectionStrings__CloudControlPlane:?Cloud database connection is required}"
        : "${ConnectionStrings__Default:?Application database connection is required}"
        : "${OC_BETA_ASSISTANT_DLL:=/app/assistant/OpenConnect.Docs.AssistantHost.dll}"
        if [ ! -r "$OC_BETA_ASSISTANT_DLL" ]; then
            echo "bootstrap: the published application host is required." >&2
            exit 1
        fi
        validate_catalog --validate-beta-all
        : "${NATS_URL:?NATS_URL is required}"
        : "${NATS_BOOTSTRAP_USER:?NATS_BOOTSTRAP_USER is required}"
        : "${NATS_BOOTSTRAP_PASSWORD:?NATS_BOOTSTRAP_PASSWORD is required}"
        : "${OC_STORAGE_BOOTSTRAP_ENDPOINT:?OC_STORAGE_BOOTSTRAP_ENDPOINT is required}"
        : "${OC_STORAGE_BOOTSTRAP_ACCESS_KEY:?OC_STORAGE_BOOTSTRAP_ACCESS_KEY is required}"
        : "${OC_STORAGE_BOOTSTRAP_SECRET_KEY:?OC_STORAGE_BOOTSTRAP_SECRET_KEY is required}"
        command -v psql >/dev/null 2>&1 && command -v nats >/dev/null 2>&1 && command -v python >/dev/null 2>&1 || {
            echo "bootstrap: psql, nats, and python are required." >&2; exit 1;
        }
        bootstrap_database
        dotnet "$OC_BETA_DOCS_DLL" --migrate-only
        dotnet "$OC_BETA_ASSISTANT_DLL" --migrate-only
        bootstrap_catalog
        bootstrap_broker
        bootstrap_storage
        ;;
    *)
        echo "bootstrap: invalid --mode '$MODE'" >&2
        exit 2
        ;;
esac
