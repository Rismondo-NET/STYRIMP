#!/bin/sh
# Runs only in the Caddy container. Before the first switch the installer's
# STYRIMP_TLS still applies, including on an upgrade from an older release.
set -eu
: "${STYRIMP_HOSTNAME:?Set the console host name}"
STYRIMP_PORTAL_MODE=shared
if [ -n "${STYRIMP_CUSTOMER_HOSTNAME:-}" ]; then STYRIMP_PORTAL_MODE="admin"; fi
export STYRIMP_PORTAL_MODE
if [ -f /certs/active ]; then
  case "$(cat /certs/active)" in
    internal) STYRIMP_TLS=internal ;;
    legacy) STYRIMP_TLS="/certs/tls.crt /certs/tls.key" ;;
    a) STYRIMP_TLS="/certs/a.crt /certs/a.key" ;;
    b) STYRIMP_TLS="/certs/b.crt /certs/b.key" ;;
    *) exit 1 ;;
  esac
  export STYRIMP_TLS
fi
case "$1" in
  run) exec caddy run --config /etc/caddy/Caddyfile ;;
  reload) exec caddy reload --force --address unix//run/caddy-admin.sock --config /etc/caddy/Caddyfile ;;
  *) exit 1 ;;
esac
