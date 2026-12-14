#!/bin/sh
set -eu
trap 'exit 0' TERM INT
while :; do
    sleep 43200 &
    wait "$!" || exit 0
    if ! python3 /app/bootstrap/bootstrap_acme.py; then
        echo acme_renewal_failed >&2
    fi
done
