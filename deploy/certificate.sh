#!/usr/bin/env bash
# Replaces the HTTPS certificate of an installed STYRIMP and reloads the reverse proxy.
#
#   sudo ./deploy/certificate.sh pem /path/to/fullchain.pem /path/to/private.key
#   sudo ./deploy/certificate.sh pfx /path/to/certificate.pfx     # asks for the password (or set STYRIMP_PFX_PASS)
#   sudo ./deploy/certificate.sh internal                         # Caddy's self-signed CA (labs only)
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=deploy/lib.sh
. "$SCRIPT_DIR/lib.sh"

case "${1:-}" in
  internal|pem|pfx) ;;
  *) echo "Usage: sudo $0 pem CERT KEY | pfx FILE | internal" >&2; exit 2 ;;
esac

require_root
require_docker
require_installed
lock_maintenance

host_alias PFX_PASS
if [ "$1" = "pfx" ] && [ -z "${STYRIMP_PFX_PASS:-}" ]; then
  read -rsp "PFX password: " STYRIMP_PFX_PASS
  echo
  export STYRIMP_PFX_PASS
fi

STYRIMP_HOSTNAME="$(env_value STYRIMP_HOSTNAME)"
export STYRIMP_INSTALL_ROOT
umask 077
STYRIMP_CERT_STAGING="$STYRIMP_PRIVATE/manual-certificate"
trap 'rm -rf "$STYRIMP_CERT_STAGING"' EXIT
install_certificate "$@" > /dev/null
unset STYRIMP_PFX_PASS
log "Checking and reloading the reverse proxy"
python3 -I "$SCRIPT_DIR/certificate.py" "$1"
log "Certificate updated for $(env_value STYRIMP_PUBLIC_URL)"
