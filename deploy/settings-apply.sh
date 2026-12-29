#!/usr/bin/env bash
# The settings service holds both the maintenance and work locks through readiness.
set -euo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
# shellcheck source=deploy/lib.sh
. "$SCRIPT_DIR/lib.sh"
require_root
require_installed
case "${1:-}" in
  drain) compose run --rm --no-deps -T api --update-ready; exit ;;
  api) set -- api ;;
  caddy) set -- caddy ;;
  both) set -- api caddy ;;
  *) die "Unknown settings action." ;;
esac
compose up -d --no-deps --no-build --force-recreate -t 300 "$@"
wait_ready "$STYRIMP_INSTALL_ROOT/current"
