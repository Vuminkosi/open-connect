#!/bin/sh
set -eu

host="${OC_BETA_PUBLIC_HOST:-}"
case "$host" in
    ''|*[!A-Za-z0-9.-]*|.*|*..*|*.)
        echo "OC_BETA_PUBLIC_HOST must be a DNS name or IPv4 address" >&2
        exit 1
        ;;
esac
if [ "${#host}" -gt 253 ]; then
    echo "OC_BETA_PUBLIC_HOST is too long" >&2
    exit 1
fi

umask 077
printf '%s 1;\n' "$host" > /tmp/openconnect-public-host.map
exec nginx -c "${OC_BETA_EDGE_CONFIG:-/etc/nginx/nginx.conf}" -g 'daemon off;'
