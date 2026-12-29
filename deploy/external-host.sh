#!/usr/bin/env bash
# Sets or clears the external host name of an Entra application proxy app whose external URL differs from
# the console host name. Caddy then also serves the requests that application proxy forwards with that Host
# header, and sign-in redirects back to the external URL for users who came in through it.
#
#   sudo ./deploy/external-host.sh styrimp-contoso.msappproxy.net
#   sudo ./deploy/external-host.sh --clear
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=deploy/lib.sh
. "$SCRIPT_DIR/lib.sh"

case "${1:-}" in
  ""|-h|--help) echo "Usage: sudo $0 HOSTNAME | --clear" >&2; exit 2 ;;
esac

require_root
require_docker
require_installed
lock_maintenance
grep -q STYRIMP_VERSION "$STYRIMP_INSTALL_ROOT/current/deploy/docker-compose.yml" \
  || die "Use the copy of the installed release: $STYRIMP_INSTALL_ROOT/current/deploy/external-host.sh"

STYRIMP_EXTERNAL_HOSTNAME=""
if [ "$1" != "--clear" ]; then
  STYRIMP_EXTERNAL_HOSTNAME="$1"
  require_hostname STYRIMP_EXTERNAL_HOSTNAME
  customer="$(env_value STYRIMP_CUSTOMER_HOSTNAME)"
  console="$(env_value STYRIMP_HOSTNAME)"
  [[ "${STYRIMP_EXTERNAL_HOSTNAME,,}" != "${customer,,}" && "${STYRIMP_EXTERNAL_HOSTNAME,,}" != "${console,,}" ]] \
    || die "Use a different external name from the console and customer portal."
fi
set_env_value STYRIMP_EXTERNAL_HOSTNAME "$STYRIMP_EXTERNAL_HOSTNAME"

log "Restarting the reverse proxy"
compose up -d --no-deps --force-recreate caddy
if [ -f "$STYRIMP_INSTALL_ROOT/update/certificate-host.json" ]; then
  export STYRIMP_INSTALL_ROOT
  python3 -I "$STYRIMP_PRIVATE/certificate.py" init
fi

if [ -f "$STYRIMP_INSTALL_ROOT/update/settings-result.json" ]; then
  export STYRIMP_INSTALL_ROOT
  python3 -I "$STYRIMP_PRIVATE/settings.py" publish
fi

if [ -z "$STYRIMP_EXTERNAL_HOSTNAME" ]; then
  log "External host name removed"
  exit 0
fi

cat <<EOF

The console now also answers requests for $STYRIMP_EXTERNAL_HOSTNAME.

Application proxy app settings:
  Internal URL:               $(env_value STYRIMP_PUBLIC_URL)/
  External URL:               https://$STYRIMP_EXTERNAL_HOSTNAME/
  Translate URLs in headers:  No   (the connector must pass the external host name through)

Add this redirect URI (Web platform) to the Entra sign-in app registration $(env_value AZURE_AD_CLIENT_ID):
  https://$STYRIMP_EXTERNAL_HOSTNAME/api/auth/callback/azure-ad
EOF
if [[ -n "$(env_value CUSTOMER_PORTAL_CLIENT_ID)" && -n "$(env_value CUSTOMER_PORTAL_CLIENT_SECRET)" ]]; then
  echo "Add this Web redirect URI to the customer portal app registration"
  echo "  https://$STYRIMP_EXTERNAL_HOSTNAME/api/customer-auth/callback/customer"
fi
