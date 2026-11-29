#!/bin/sh
set -eu
/bin/sh /bootstrap-assets/current/scripts/edge-entrypoint.sh &
master=$!
stop() {
    kill -TERM "$master" 2>/dev/null || :
    wait "$master" || :
    exit 0
}
trap stop TERM INT
revision="$(readlink /run/edge-tls/current)"
while kill -0 "$master" 2>/dev/null; do
    sleep 30 &
    wait "$!" || :
    next="$(readlink /run/edge-tls/current || :)"
    if [ -n "$next" ] && [ "$next" != "$revision" ]; then
        if nginx -t -c "$OC_BETA_EDGE_CONFIG" >/dev/null 2>&1 && kill -HUP "$master"; then
            revision="$next"
        else
            echo edge_certificate_reload_failed >&2
        fi
    fi
done
wait "$master"
