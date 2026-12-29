#!/usr/bin/env bash
# SSH recovery for the approved runtime client-secret overrides.
set -euo pipefail
{ set +x; } 2>/dev/null
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=deploy/lib.sh
. "$SCRIPT_DIR/lib.sh"

usage() {
  cat <<EOF
Usage:
  sudo $0 replace KEY [--client-id GUID] --expires-at UTC_TIMESTAMP --reason "Recovery reason"
  sudo $0 clear KEY|all --reason "Recovery reason"

KEY: AZURE_AD_CLIENT_SECRET, PARTNER_CENTER_CLIENT_SECRET or CUSTOMER_PORTAL_CLIENT_SECRET
Only a customer app replacement requires --client-id.
Replacement values are read silently from the terminal; never put them in arguments.
Clear restores the environment bootstrap value. Clear all also repairs a corrupt store.
EOF
}

case "${1:-}" in -h|--help) usage; exit 0 ;; esac
action="${1:-}"; credential="${2:-}"
[ $# -ge 2 ] || { usage >&2; exit 1; }
shift 2
client_args=()
expires_at=""
reason=""
while [ $# -gt 0 ]; do
  case "$1" in
    --client-id) client_args=(--client-id "${2:?--client-id needs a GUID}"); shift 2 ;;
    --expires-at) expires_at="${2:?--expires-at needs a UTC timestamp}"; shift 2 ;;
    --reason) reason="${2:?--reason needs a non-secret reason}"; shift 2 ;;
    *) die "Unknown option: $1" ;;
  esac
done
if [[ "$action:$credential" == replace:CUSTOMER_PORTAL_CLIENT_SECRET ]]; then
  [[ ${client_args[1]:-} =~ ^[[:xdigit:]]{8}(-[[:xdigit:]]{4}){3}-[[:xdigit:]]{12}$ ]] || die "Enter --client-id with the customer app ID."
elif (( ${#client_args[@]} )); then
  die "Only a customer app replacement takes --client-id."
fi
case "$action:$credential" in
  replace:CUSTOMER_PORTAL_CLIENT_SECRET|replace:AZURE_AD_CLIENT_SECRET|replace:PARTNER_CENTER_CLIENT_SECRET) [ -n "$expires_at" ] || die "A replacement expiry date is required." ;;
  clear:CUSTOMER_PORTAL_CLIENT_SECRET|clear:AZURE_AD_CLIENT_SECRET|clear:PARTNER_CENTER_CLIENT_SECRET|clear:all) [ -z "$expires_at" ] || die "Clear does not take an expiry date." ;;
  *) die "Choose replace with an approved key, or clear with an approved key or all." ;;
esac
[ -n "$reason" ] && [ "${#reason}" -le 500 ] || die "A non-secret recovery reason of up to 500 characters is required."
case "$reason" in *$'\n'*|*$'\r'*) die "The recovery reason must fit on one line." ;; esac
require_root
require_installed
lock_maintenance
validate_client_secrets_key "$(env_value CLIENT_SECRETS_ENCRYPTION_KEY)"
grep -q 'client_secrets:' "$STYRIMP_INSTALL_ROOT/current/deploy/docker-compose.yml" \
  || die "This installed release does not support encrypted credentials."
require_docker

if [ "$action" = replace ]; then
  replacement=""
  confirmation=""
  trap 'unset replacement confirmation' EXIT
  read -rsp 'New client secret: ' replacement </dev/tty
  printf '\n' >&2
  read -rsp 'Repeat client secret: ' confirmation </dev/tty
  printf '\n' >&2
  [ -n "$replacement" ] && [ "$replacement" = "$confirmation" ] || die "The values are empty or do not match."
  printf '%s' "$replacement" | compose run --rm --no-deps -T api \
    --client-secrets replace "$credential" "${client_args[@]}" --expires-at "$expires_at" --reason "$reason"
else
  compose run --rm --no-deps -T api --client-secrets clear "$credential" --reason "$reason"
fi
