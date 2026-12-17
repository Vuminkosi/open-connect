#!/bin/sh
set -eu

case "${1:-}" in
    initialize|refresh) mode="$1" ;;
    *) echo 'clamav_update_mode_invalid' >&2; exit 1 ;;
esac

umask 077
token_file=/run/openconnect-meta-token/proxy-token
if [ ! -f "$token_file" ] || [ ! -r "$token_file" ]; then
    echo 'clamav_proxy_token_unavailable' >&2
    exit 1
fi
token="$(cat "$token_file")"
case "$token" in
    *[!A-Za-z0-9_-]*|'') echo 'clamav_proxy_token_invalid' >&2; exit 1 ;;
esac
if [ "${#token}" -lt 32 ] || [ "${#token}" -gt 128 ]; then
    echo 'clamav_proxy_token_invalid' >&2
    exit 1
fi
config="$(mktemp /tmp/freshclam.XXXXXXXX)"
{
    printf '%s\n' 'DatabaseDirectory /var/lib/clamav' 'DatabaseMirror database.clamav.net' \
        'HTTPProxyServer clamav-egress' 'HTTPProxyPort 8080' 'HTTPProxyUsername openconnect'
    printf 'HTTPProxyPassword %s\n' "$token"
    printf '%s\n' 'TestDatabases yes' 'MaxAttempts 3' 'ConnectTimeout 30' 'ReceiveTimeout 120'
} > "$config"
unset token
if [ "$mode" = refresh ]; then
    # The initialization already refreshed the cache; wait before the first periodic check.
    sleep 43200
    exec /usr/bin/freshclam --quiet --no-dns --daemon --foreground --checks=2 --config-file="$config"
fi
db_dir=/var/lib/clamav
status=0
/usr/bin/freshclam --quiet --no-dns --config-file="$config" || status=$?
if [ "$status" -ne 0 ]; then
    if { [ -s "$db_dir/main.cvd" ] || [ -s "$db_dir/main.cld" ]; } &&
       { [ -s "$db_dir/daily.cvd" ] || [ -s "$db_dir/daily.cld" ]; }; then
        echo 'clamav_update_deferred_using_cached_database' >&2
        exit 0
    fi
    exit "$status"
fi
