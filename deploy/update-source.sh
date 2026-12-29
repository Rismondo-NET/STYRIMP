#!/usr/bin/env bash
# Host-only release source. Never pass a token on the command line.
set -euo pipefail
{ set +x; } 2>/dev/null
# shellcheck source=deploy/lib.sh
. "$(dirname "${BASH_SOURCE[0]}")/lib.sh"
require_root
require_installed
export STYRIMP_INSTALL_ROOT
helper="$STYRIMP_PRIVATE/updater.py"
case "${1:-}" in
  test)
    [ -f "$helper" ] || die "Console updates are unavailable. Check Python 3 and systemd."
    python3 -I "$helper" test
    log "The release source is accessible."
    exit ;;
  set|remove) ;;
  *) die "Usage: sudo $0 set [owner/repository] | test | remove" ;;
esac
lock_maintenance
# A queued console request could otherwise undo this change right after it.
if [ -e "$STYRIMP_INSTALL_ROOT/update/inbox/request.json" ] || [ -e "$STYRIMP_PRIVATE/claimed" ]; then
  die "A request from the console is waiting. Try again in a minute."
fi
token=""
# Discard a prepared release first, so an interruption below cannot leave one from the previous source.
discard() { if [ -f "$helper" ]; then python3 -I "$helper" init; fi; }
if [ "$1" = set ]; then
  repository="${2:-$(env_value UPDATE_REPOSITORY)}"
  repository="${repository:-Rismondo-NET/STYRIMP}"
  [[ "$repository" =~ ^[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9_][A-Za-z0-9_.-]{0,99}$ ]] || die "Enter the repository as owner/name."
  if [ -t 0 ]; then
    read -rsp "GitHub read token (leave blank for public releases): " token
    printf '\n' >&2
  else
    read -r token || [ -n "$token" ]
  fi
  [[ "$token" =~ ^[A-Za-z0-9_]{0,512}$ ]] || die "The update token format is invalid."
  discard
  # Publish the repository and its token together, including on rotation.
  tmp="$(mktemp "$STYRIMP_ENV_FILE.XXXXXX")"
  trap 'rm -f "$tmp"' EXIT
  sed '/^UPDATE_REPOSITORY=/d; /^UPDATE_GITHUB_TOKEN=/d' "$STYRIMP_ENV_FILE" > "$tmp"
  printf "UPDATE_REPOSITORY='%s'\nUPDATE_GITHUB_TOKEN='%s'\n" "$repository" "$token" >> "$tmp"
  mv -f "$tmp" "$STYRIMP_ENV_FILE"
else
  discard
  set_env_value UPDATE_GITHUB_TOKEN ""
fi
unset token
discard
log "Update source saved. Changing the repository or token discards a prepared release."
