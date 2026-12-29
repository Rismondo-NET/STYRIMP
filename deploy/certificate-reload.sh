#!/usr/bin/env bash
# Called by the host certificate transaction with the maintenance lock held.
set -euo pipefail
# shellcheck source=deploy/lib.sh
. "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
if [ "${1:-}" = authority ]; then
  compose exec -T caddy cat /data/caddy/pki/authorities/local/root.crt
elif [ "${1:-}" = recover-stopped ]; then
  compose up -d --no-deps --force-recreate caddy
else
  compose exec -T caddy sh /etc/caddy/caddy-tls.sh reload
fi
