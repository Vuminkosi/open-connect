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
        nats --server "$NATS_URL" --user "$NATS_BOOTSTRAP_USER" --password "$NATS_BOOTSTRAP_PASSWORD" \
            stream edit "$stream" \
            --subjects "$subjects" \
            --max-msgs "$max_msgs" \
            --max-bytes "$max_bytes" \
            --max-age "$max_age" \
            --force >/dev/null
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
    : "${POSTGRES_PASSWORD:?POSTGRES_PASSWORD is required}"

    echo "bootstrap[database]: verifying logical databases..."
    PGPASSWORD="$POSTGRES_PASSWORD" psql -h "$POSTGRES_HOST" -p "$POSTGRES_PORT" -U "$POSTGRES_USER" -d postgres -v ON_ERROR_STOP=1 <<'SQL'
SELECT 'CREATE DATABASE openconnect_cloud'
WHERE NOT EXISTS (SELECT FROM pg_database WHERE datname = 'openconnect_cloud')\gexec
SELECT 'CREATE DATABASE openconnect_app'
WHERE NOT EXISTS (SELECT FROM pg_database WHERE datname = 'openconnect_app')\gexec
SQL
    echo "bootstrap[database]: logical databases verified."
}

bootstrap_catalog() {
    echo "bootstrap[catalog]: capability and deployment catalog initialization is not implemented." >&2
    return 1
}

case "$MODE" in
    broker)   bootstrap_broker ;;
    storage)  bootstrap_storage ;;
    database) bootstrap_database ;;
    catalog)  bootstrap_catalog ;;
    all)
        # Do not mutate infrastructure when a required bootstrap phase cannot run.
        bootstrap_catalog
        bootstrap_database
        bootstrap_broker
        bootstrap_storage
        ;;
    *)
        echo "bootstrap: invalid --mode '$MODE'" >&2
        exit 2
        ;;
esac
