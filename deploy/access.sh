#!/usr/bin/env bash
# Review the restored access list from the installation host.
set -euo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=deploy/lib.sh
. "$SCRIPT_DIR/lib.sh"
require_root
require_installed
require_docker
lock_maintenance
access() { compose run --rm --no-deps -T api --access "$@"; }
usage() { die "Use status, pause, use-record <file>, open --all or open --customer <tenant-id>. Add --yes to confirm opening."; }

case "${1:-}" in
  status|pause) [ "$#" = 1 ] || usage; access "$1" ;;
  use-record)
    [ "$#" = 2 ] && [ -f "$2" ] || usage
    name="$(basename "$2")"
    if [[ "$name" =~ ^styrimp-access-([0-9]{8}-[0-9]{6})\.json$ ]]; then
      sums="$(dirname "$2")/styrimp-checksums-${BASH_REMATCH[1]}.sha256"
      if [ -f "$sums" ]; then
        expected="$(awk -v name="$name" '$2 == name { print $1 }' "$sums")"
        [ "$(sha256sum < "$2")" = "$expected  -" ] || die "The access copy is damaged. Choose another backup."
      fi
    fi
    access use-record < "$2" ;;
  open)
    shift
    yes=0
    args=()
    for arg in "$@"; do
      if [ "$arg" = --yes ]; then yes=1; else args+=("$arg"); fi
    done
    case "${args[0]:-}" in
      --all) [ "${#args[@]}" = 1 ] || usage ;;
      --customer) [ "${#args[@]}" = 2 ] || usage ;;
      *) usage ;;
    esac
    access status
    if [ "$yes" = 0 ]; then
      read -rp "Have you checked everyone listed for this selection? Type open to continue: " answer </dev/tty
      [ "$answer" = open ] || die "Access was not opened."
    fi
    access open "${args[@]}"
    access status ;;
  *) usage ;;
esac
