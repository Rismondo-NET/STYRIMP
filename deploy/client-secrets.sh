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
  sudo $0 prepare KEY --client-id GUID --expires-at UTC_TIMESTAMP --reason "Recovery reason"
  sudo $0 review KEY --reason "Recovery reason"
  sudo $0 switch|force-switch|discard|back|force-back|finish KEY --revision GUID --reason "Recovery reason"
  sudo $0 clear-app KEY --reason "Recovery reason"
  sudo $0 clear KEY|apps|all --reason "Recovery reason"

KEY: AZURE_AD_CLIENT_SECRET, PARTNER_CENTER_CLIENT_SECRET or CUSTOMER_PORTAL_CLIENT_SECRET
For replace, only the customer app needs --client-id. Use prepare to change an app.
Use review before switching. For MSP, use the console trial or emergency force-switch.
MSP force-switch skips the trial and automatic return. Keep SSH available until sign-in works.
Only force-back skips the previous app check. Verify the previous app first.
Replacement values are read silently from the terminal; never put them in arguments.
clear KEY removes only the original override. Remove any replacement with clear-app KEY first.
clear apps removes Partner Center and Customer Portal replacements. clear all resets all apps and original overrides.
clear, clear-app and force-back report device operations and proceed even while work is running.
EOF
}

case "${1:-}" in -h|--help) usage; exit 0 ;; esac
action="${1:-}"; credential="${2:-}"
[ $# -ge 2 ] || { usage >&2; exit 1; }
shift 2
client_args=()
revision_args=()
expires_at=""
reason=""
while [ $# -gt 0 ]; do
  case "$1" in
    --revision) revision_args=(--revision "${2:?--revision needs a GUID}"); shift 2 ;;
    --client-id) client_args=(--client-id "${2:?--client-id needs a GUID}"); shift 2 ;;
    --expires-at) expires_at="${2:?--expires-at needs a UTC timestamp}"; shift 2 ;;
    --reason) reason="${2:?--reason needs a non-secret reason}"; shift 2 ;;
    *) die "Unknown option: $1" ;;
  esac
done
case "$action" in
  prepare|review|switch|force-switch|discard|back|force-back|finish|clear-app)
    case "$credential" in
      AZURE_AD_CLIENT_SECRET)
        if [[ "$action" == switch ]]; then die "Use the console for a trial sign-in or force-switch for emergency recovery."; fi
        if [[ "$action" == force-switch ]]; then warn "Emergency switch without trial or automatic return. Staff must sign in again. Keep SSH access open."; fi ;;
      PARTNER_CENTER_CLIENT_SECRET|CUSTOMER_PORTAL_CLIENT_SECRET)
        if [[ "$action" == force-switch ]]; then die "Only the MSP app supports force-switch."; fi ;;
      *) die "Choose MSP, Partner Center or Customer Portal." ;;
    esac ;;
esac
if [[ "$action" == prepare || "$action:$credential" == replace:CUSTOMER_PORTAL_CLIENT_SECRET ]]; then
  [[ ${client_args[1]:-} =~ ^[[:xdigit:]]{8}(-[[:xdigit:]]{4}){3}-[[:xdigit:]]{12}$ ]] || die "Enter --client-id with the app ID."
elif (( ${#client_args[@]} )); then
  die "Only a customer app replacement takes --client-id."
fi
case "$action" in
  switch|force-switch|discard|back|force-back|finish)
    [[ ${revision_args[1]:-} =~ ^[[:xdigit:]]{8}(-[[:xdigit:]]{4}){3}-[[:xdigit:]]{12}$ ]] || die "Run review first and enter its --revision." ;;
  *) (( ${#revision_args[@]} == 0 )) || die "This command does not take a revision." ;;
esac
case "$action:$credential" in
  prepare:*|replace:CUSTOMER_PORTAL_CLIENT_SECRET|replace:AZURE_AD_CLIENT_SECRET|replace:PARTNER_CENTER_CLIENT_SECRET) [ -n "$expires_at" ] || die "A replacement expiry date is required." ;;
  clear-app:*|review:*|switch:*|force-switch:*|discard:*|back:*|force-back:*|finish:*|clear:CUSTOMER_PORTAL_CLIENT_SECRET|clear:AZURE_AD_CLIENT_SECRET|clear:PARTNER_CENTER_CLIENT_SECRET|clear:apps|clear:all) [ -z "$expires_at" ] || die "This command does not take an expiry date." ;;
  *) die "Choose an approved command and app key. See --help for recovery options." ;;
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

if [[ "$action" == replace || "$action" == prepare ]]; then
  replacement=""
  confirmation=""
  trap 'unset replacement confirmation' EXIT
  read -rsp 'New client secret: ' replacement </dev/tty
  printf '\n' >&2
  read -rsp 'Repeat client secret: ' confirmation </dev/tty
  printf '\n' >&2
  [ -n "$replacement" ] && [ "$replacement" = "$confirmation" ] || die "The values are empty or do not match."
  printf '%s' "$replacement" | compose run --rm --no-deps -T api \
    --client-secrets "$action" "$credential" "${client_args[@]}" --expires-at "$expires_at" --reason "$reason"
else
  compose run --rm --no-deps -T api --client-secrets "$action" "$credential" "${revision_args[@]}" --reason "$reason"
fi
