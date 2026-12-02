#!/bin/sh
set -eu

template="${NATS_TEMPLATE_PATH:-/etc/nats/nats.template.conf}"
rendered="${NATS_RENDERED_CONFIG:-/tmp/nats.conf}"

[ -r "$template" ] || {
  echo "nats-entrypoint: configuration template is not readable" >&2
  exit 1
}

read_secret() {
  var_name="$1"
  file_var="${var_name}_FILE"
  eval "file_path=\${$file_var:-}"
  if [ -n "$file_path" ]; then
    [ -r "$file_path" ] || { echo "nats-entrypoint: credential file unavailable" >&2; return 1; }
    tr -d '\r\n' < "$file_path"
    return 0
  fi
  eval "direct_val=\${$var_name:-}"
  printf '%s' "$direct_val"
}

app_user="$(read_secret NATS_APP_USER)"
app_pass="$(read_secret NATS_APP_PASSWORD)"
boot_user="$(read_secret NATS_BOOTSTRAP_USER)"
boot_pass="$(read_secret NATS_BOOTSTRAP_PASSWORD)"

[ -n "$app_user" ] || { echo "nats-entrypoint: NATS_APP_USER is required" >&2; exit 1; }
[ -n "$app_pass" ] || { echo "nats-entrypoint: NATS_APP_PASSWORD is required" >&2; exit 1; }
[ -n "$boot_user" ] || { echo "nats-entrypoint: NATS_BOOTSTRAP_USER is required" >&2; exit 1; }
[ -n "$boot_pass" ] || { echo "nats-entrypoint: NATS_BOOTSTRAP_PASSWORD is required" >&2; exit 1; }
for value in "$app_user" "$app_pass" "$boot_user" "$boot_pass"; do
  printf '%s' "$value" | LC_ALL=C grep -Eq '^[-A-Za-z0-9._~!@#%+=:]+$' || {
    echo "nats-entrypoint: invalid credential format" >&2; exit 1;
  }
done

umask 077
awk \
  -v app_user="$app_user" \
  -v app_pass="$app_pass" \
  -v boot_user="$boot_user" \
  -v boot_pass="$boot_pass" \
  '{
    gsub(/\$NATS_APP_USER/, app_user);
    gsub(/\$NATS_APP_PASSWORD/, app_pass);
    gsub(/\$NATS_BOOTSTRAP_USER/, boot_user);
    gsub(/\$NATS_BOOTSTRAP_PASSWORD/, boot_pass);
    print;
  }' "$template" > "$rendered"

exec nats-server -c "$rendered" -js
