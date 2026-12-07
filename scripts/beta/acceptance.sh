#!/bin/sh
# OpenConnect Production Beta — Acceptance Test Runner (R1)
# Executes real beta acceptance suites and emits content-free machine-readable evidence.
# Never treats missing prerequisites or skipped live checks as PASS.
#
# Usage:
#   ./scripts/beta/acceptance.sh --suite core|security|resilience|capacity --output <dir> [--env-file .env.beta]
set -eu

SUITE=""
OUTPUT_DIR=""
ENV_FILE=".env.beta"

while [ "$#" -gt 0 ]; do
    case "$1" in
        --suite)
            shift
            [ "$#" -gt 0 ] || { echo "acceptance: --suite requires a value" >&2; exit 2; }
            SUITE="$1"
            ;;
        --output)
            shift
            [ "$#" -gt 0 ] || { echo "acceptance: --output requires a directory" >&2; exit 2; }
            OUTPUT_DIR="$1"
            ;;
        --env-file)
            shift
            [ "$#" -gt 0 ] || { echo "acceptance: --env-file requires a path" >&2; exit 2; }
            ENV_FILE="$1"
            ;;
        -h|--help)
            echo "Usage: $0 --suite core|security|resilience|capacity --output <dir> [--env-file .env.beta]"
            exit 0
            ;;
        *)
            echo "acceptance: unknown argument: $1" >&2
            exit 2
            ;;
    esac
    shift
done

case "$SUITE" in
    core|security|resilience|capacity) ;;
    "")
        echo "acceptance: --suite is required (core|security|resilience|capacity)" >&2
        exit 2
        ;;
    *)
        echo "acceptance: unsupported suite '$SUITE' (expected core|security|resilience|capacity)" >&2
        exit 2
        ;;
esac

if [ -z "$OUTPUT_DIR" ]; then
    echo "acceptance: --output <dir> is required" >&2
    exit 2
fi

mkdir -p "$OUTPUT_DIR"
GATES_FILE="$OUTPUT_DIR/.gates.tsv"
: > "$GATES_FILE"

TIMESTAMP_UTC="$(date -u +%Y-%m-%dT%H:%M:%SZ 2>/dev/null || echo unknown)"
GIT_SHA="$(git rev-parse HEAD 2>/dev/null || echo unknown)"
FAILED_GATES=0
TOTAL_GATES=0

# Parse nonsecret variable safely without executing env file or echoing secrets.
get_env_var() {
    key="$1"
    [ -r "$ENV_FILE" ] || return 0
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

record_gate() {
    gate_name="$1"
    gate_status="$2"
    gate_rc="$3"
    gate_ms="$4"
    gate_log="$5"
    TOTAL_GATES=$((TOTAL_GATES + 1))
    if [ "$gate_status" != "passed" ]; then
        FAILED_GATES=$((FAILED_GATES + 1))
    fi
    printf '%s\t%s\t%s\t%s\t%s\n' "$gate_name" "$gate_status" "$gate_rc" "$gate_ms" "$gate_log" >> "$GATES_FILE"
}

write_summary() {
    overall="passed"
    if [ "$FAILED_GATES" -gt 0 ] || [ "$TOTAL_GATES" -eq 0 ]; then
        overall="failed"
    fi
    summary_path="$OUTPUT_DIR/summary.json"
    {
        printf '{\n'
        printf '  "schemaVersion": "openconnect.beta-acceptance.v1",\n'
        printf '  "suite": "%s",\n' "$SUITE"
        printf '  "gitSha": "%s",\n' "$GIT_SHA"
        printf '  "timestampUtc": "%s",\n' "$TIMESTAMP_UTC"
        printf '  "status": "%s",\n' "$overall"
        printf '  "totalGates": %s,\n' "$TOTAL_GATES"
        printf '  "failedGates": %s,\n' "$FAILED_GATES"
        printf '  "gates": [\n'
        first=1
        while IFS='	' read -r g_name g_status g_rc g_ms g_log; do
            [ -n "$g_name" ] || continue
            if [ "$first" -eq 0 ]; then
                printf ',\n'
            fi
            first=0
            printf '    {"name": "%s", "status": "%s", "exitCode": %s, "durationMs": %s, "logFile": "%s"}' \
                "$g_name" "$g_status" "$g_rc" "$g_ms" "$g_log"
        done < "$GATES_FILE"
        printf '\n  ]\n'
        printf '}\n'
    } > "$summary_path"
    rm -f "$GATES_FILE"
}

run_gate() {
    gate_name="$1"
    shift
    log_file="$gate_name.log"
    log_path="$OUTPUT_DIR/$log_file"
    start_s="$(date +%s 2>/dev/null || echo 0)"
    set +e
    "$@" > "$log_path" 2>&1
    rc=$?
    set -e
    end_s="$(date +%s 2>/dev/null || echo 0)"
    dur_ms=$(( (end_s - start_s) * 1000 ))
    if [ "$dur_ms" -lt 0 ]; then dur_ms=0; fi
    if [ "$rc" -eq 0 ]; then
        echo "[PASS] $gate_name"
        record_gate "$gate_name" "passed" "$rc" "$dur_ms" "$log_file"
    else
        echo "[FAIL] $gate_name (exit $rc)" >&2
        record_gate "$gate_name" "failed" "$rc" "$dur_ms" "$log_file"
    fi
}

check_live_edge_probe() {
    origin="$1"
    path="$2"
    expected_code="$3"
    if ! command -v curl >/dev/null 2>&1; then
        echo "curl is required for live edge acceptance probes" >&2
        return 127
    fi
    code="$(curl -skS --max-time 10 -o /dev/null -w '%{http_code}' "${origin}${path}")" || return 1
    if [ "$code" != "$expected_code" ]; then
        echo "Expected HTTP $expected_code from ${origin}${path}, observed $code" >&2
        return 1
    fi
    echo "Observed HTTP $code from ${origin}${path}"
    return 0
}

run_capacity_probe() {
    origin="$1"
    if ! command -v curl >/dev/null 2>&1; then
        echo "curl is required for capacity acceptance probes" >&2
        return 127
    fi
    failures=0
    i=1
    while [ "$i" -le 20 ]; do
        code="$(curl -skS --max-time 5 -o /dev/null -w '%{http_code}' "${origin}/health/live" 2>/dev/null || echo 000)"
        if [ "$code" != "200" ]; then
            failures=$((failures + 1))
        fi
        i=$((i + 1))
    done
    echo "Capacity probe completed: 20 requests, failures=$failures"
    [ "$failures" -eq 0 ]
}

# Prerequisite 1: env file must exist and pass preflight without printing secrets.
if [ ! -r "$ENV_FILE" ]; then
    echo "[FAIL] preflight: env file missing or unreadable: $ENV_FILE" >&2
    record_gate "preflight" "failed" "1" "0" "none"
    write_summary
    exit 1
fi

run_gate "preflight" sh ./scripts/beta/preflight.sh --env-file "$ENV_FILE"
if [ "$FAILED_GATES" -gt 0 ]; then
    write_summary
    exit 1
fi

# Resolve live edge origin (required for real-system acceptance — never silently skipped).
EDGE_ORIGIN="${OC_BETA_EDGE_ORIGIN:-}"
if [ -z "$EDGE_ORIGIN" ]; then
    PUBLIC_HOST="$(get_env_var OC_BETA_PUBLIC_HOST)"
    if [ -n "$PUBLIC_HOST" ]; then
        EDGE_ORIGIN="https://${PUBLIC_HOST}"
    fi
fi

if [ -z "$EDGE_ORIGIN" ]; then
    echo "[FAIL] edge_origin_prereq: OC_BETA_EDGE_ORIGIN or OC_BETA_PUBLIC_HOST is required" >&2
    record_gate "edge_origin_prereq" "failed" "1" "0" "none"
    write_summary
    exit 1
fi

PYTHON_BIN="python3"
if ! command -v "$PYTHON_BIN" >/dev/null 2>&1; then
    PYTHON_BIN="python"
fi

case "$SUITE" in
    core)
        run_gate "compose_config" docker compose --env-file "$ENV_FILE" -f docker-compose-beta.yml config --quiet
        run_gate "compose_topology_tests" "$PYTHON_BIN" -m unittest tests/compose/test_beta_compose.py
        run_gate "edge_certificate_tests" "$PYTHON_BIN" -m unittest \
            tests/compose/test_bootstrap_public_certificate.py tests/compose/test_bootstrap_acme.py
        run_gate "cloud_gateway_tests" node --test cloud/gateway/*.test.mjs
        run_gate "edge_health_live" check_live_edge_probe "$EDGE_ORIGIN" "/health/live" "200"
        run_gate "edge_release_ready" check_live_edge_probe "$EDGE_ORIGIN" "/health/release-ready" "200"
        ;;
    security)
        run_gate "privacy_unit_tests" dotnet test tests/Unit/OpenConnect.Privacy.Tests/OpenConnect.Privacy.Tests.csproj -c Release --no-restore
        run_gate "security_evidence_tests" dotnet test site/OpenConnect.Docs.Tests/OpenConnect.Docs.Tests.csproj -c Release --no-restore --filter "FullyQualifiedName~CloudSecurityEvidencePersistenceAndStatsTests"
        run_gate "document_endpoint_tests" dotnet test tests/Unit/OpenConnect.Hosting.Tests/OpenConnect.Hosting.Tests.csproj -c Release --no-restore --filter "FullyQualifiedName~DocumentEndpointsTests"
        run_gate "edge_waf_crs_block" check_live_edge_probe "$EDGE_ORIGIN" "/?oc_waf_probe=%3Cscript%3Ealert(1)%3C/script%3E" "403"
        ;;
    resilience)
        run_gate "assistant_host_durability_tests" dotnet test tests/Unit/OpenConnect.Docs.AssistantHost.Tests/OpenConnect.Docs.AssistantHost.Tests.csproj -c Release --no-restore
        run_gate "ef_persistence_tests" dotnet test tests/Unit/OpenConnect.Persistence.EFCore.Tests/OpenConnect.Persistence.EFCore.Tests.csproj -c Release --no-restore --filter "FullyQualifiedName~DocumentServicePersistenceTests|FullyQualifiedName~EfNativeAgentSessionStoreTests"
        run_gate "edge_release_ready" check_live_edge_probe "$EDGE_ORIGIN" "/health/release-ready" "200"
        ;;
    capacity)
        run_gate "edge_capacity_probe" run_capacity_probe "$EDGE_ORIGIN"
        ;;
esac

write_summary
if [ "$FAILED_GATES" -gt 0 ]; then
    echo "acceptance[$SUITE]: FAILED ($FAILED_GATES/$TOTAL_GATES gates failed). Summary: $OUTPUT_DIR/summary.json" >&2
    exit 1
fi

echo "acceptance[$SUITE]: PASSED ($TOTAL_GATES/$TOTAL_GATES gates passed). Summary: $OUTPUT_DIR/summary.json"
exit 0
