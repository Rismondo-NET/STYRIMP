#!/usr/bin/env bash
# Manual and console updates use the same journalled transaction.
set -euo pipefail
SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
SOURCE_DIR="$(cd "$SCRIPT_DIR/.." && pwd -P)"
# shellcheck source=deploy/lib.sh
. "$SCRIPT_DIR/lib.sh"
if [ "$#" -gt 1 ] && { [ "$1" != --images ] || [ "$#" -ne 2 ] || [ "$2" = --force ]; }; then
  die "Choose one update option. --force builds locally and needs internet access."
fi
case "${1:-}" in
  --images)
    [ "$#" -eq 2 ] && [ -n "$2" ] || die "Supply the image bundle after --images."
    [ "${STYRIMP_CONSOLE_UPDATE:-}" != 1 ] || die "Use --images only for a manual update."
    ;;
  ""|--force|--resume) ;;
  -h|--help) echo "Usage: sudo $0 [--force|--resume|--images FILE]"; exit 0 ;;
  *) die "Unknown option: $1" ;;
esac
require_root
require_docker
export STYRIMP_INSTALL_ROOT
umask 077
operation="$STYRIMP_PRIVATE/operation"
# An operator can also resume a console transaction by hand. Keep its request
# and outcome attached to the same host record, even on a failed rollback.
if [ "${1:-}" = --resume ] && [ -f "$operation/console" ] && [ -f "$STYRIMP_PRIVATE/journal" ]; then
  exec python3 -I "$STYRIMP_PRIVATE/updater.py" recover
fi
if [ "${STYRIMP_CONSOLE_UPDATE:-}" != 1 ]; then lock_installation; fi
if [ "${1:-}" = --resume ]; then
  [ -f "$STYRIMP_PRIVATE/journal" ] || die "There is no interrupted update."
  exec bash "$operation/update-steps.sh" resume
fi
require_installed
[ ! -e "$STYRIMP_PRIVATE/backup-journal" ] || die "Recover the backup first. See docs/INSTALL.md."
[ ! -e "$STYRIMP_PRIVATE/settings-journal" ] || die "Recover general settings first. See docs/INSTALL.md."
[ ! -e "$STYRIMP_PRIVATE/certificate-journal" ] || die "Recover the certificate change first. See docs/INSTALL.md."
[ ! -e "$STYRIMP_PRIVATE/restore-journal" ] || die "A restore was interrupted. Run restore.sh --recover first."
if [ "${STYRIMP_CONSOLE_UPDATE:-}" = 1 ]; then
  [ "$SCRIPT_DIR" = "$STYRIMP_PRIVATE" ] || die "Run the installed host updater."
  SOURCE_DIR="${STYRIMP_PREPARED_TREE:?Missing staged release}"
fi
[ ! -e "$STYRIMP_PRIVATE/journal" ] || die "An update needs recovery first. Run update.sh --resume."
require_one_spelling
new_version="$(release_version "$SOURCE_DIR")"
old_version="$(env_value STYRIMP_VERSION)"
for version in "$new_version" "$old_version"; do
  [[ "$version" =~ ^[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}(-dev\.[0-9a-f]{7,40})?$ ]] || die "Invalid release version."
done
# A previous cutover counts only on versions that already enforce staff membership.
# A restored older database can lack that marker even on a recent installation.
STAFF_MINIMUM_VERSION=0.4.19
STAFF_RECOMMENDED_VERSION=0.4.20
STAFF_CUTOVER_VERSION=0.4.21-dev
# As in updater.newer, a stable release follows development builds of the same version.
cutover="$(python3 -I - "$new_version" "$old_version" "$STAFF_MINIMUM_VERSION" "$STAFF_CUTOVER_VERSION" <<'PYTHON'
import sys

def order(version):
    base, suffix, _ = version.partition("-")
    return (*map(int, base.split(".")), not suffix)

new, old, preparation, boundary = map(order, sys.argv[1:])
if old < boundary <= new:
    print("prepare" if old < preparation else "check")
elif boundary <= old <= new:
    print("later")
sys.exit(new < old)
PYTHON
)" || die "Version $new_version is older than installed version $old_version. Choose the same or a newer release."
case "$cutover" in
  prepare)
    warn "Install $STAFF_RECOMMENDED_VERSION first from https://github.com/Rismondo-NET/STYRIMP/releases/tag/v$STAFF_RECOMMENDED_VERSION. Then add acct to STYRIMP - MSP access tokens and sign in again as a Partner.Admin member before updating."
    exit 42 ;;
  check|later)
    if [ "$cutover" = check ]; then
      sign_in_inventory || warn "Customer and staff sign-in counts could not be checked."
    fi
    staff_confirmed "$cutover" || exit 42 ;;
esac
if [ "$new_version" = "$old_version" ] && [ "${1:-}" != --force ]; then
  die "Version $new_version is already installed. Use --force to rebuild locally and restart it. This needs internet access."
fi
log "Updating STYRIMP $old_version -> $new_version"
if [ "${1:-}" = --images ]; then
  log "Verifying and loading trial images"
  python3 -I "$SCRIPT_DIR/images.py" load "$2" --version "$new_version" --trial
fi
credential_key="$(env_value CLIENT_SECRETS_ENCRYPTION_KEY)"
if [ -z "$credential_key" ]; then
  credential_key="$(generate_client_secrets_key)"
  set_env_value CLIENT_SECRETS_ENCRYPTION_KEY "$credential_key"
fi
validate_client_secrets_key "$credential_key"
unset credential_key
prepare_exchange

# Keep the scripts and the candidate independent of current, including for --force.
rm -rf "$operation"
mkdir -p "$operation/release"
if [ -n "$cutover" ]; then printf '%s\n' "$cutover" > "$operation/check-staff"; fi
if [ "${1:-}" = --images ]; then touch "$operation/images"; fi
if [ "${STYRIMP_CONSOLE_UPDATE:-}" = 1 ]; then touch "$operation/console"; fi
# Some 0.1.x drivers installed only the updater. Use the committed release
# for its backup helpers, never the downloaded candidate.
helpers="$SCRIPT_DIR"
if [ "${STYRIMP_CONSOLE_UPDATE:-}" = 1 ]; then helpers="$STYRIMP_INSTALL_ROOT/current/deploy"; fi
cp "$SCRIPT_DIR"/{lib,backup,restore,update-steps}.sh "$SCRIPT_DIR/update-trial.yml" "$helpers"/{backups,certificate,updater}.py "$operation/"
tar -C "$SOURCE_DIR" --exclude=./.git --exclude=./.env --exclude=./answers.env --exclude=./.data \
  --exclude='styrimp-images-*.tar.gz*' --exclude='*/node_modules' --exclude='*/bin' --exclude='*/obj' -cf - . | tar -C "$operation/release" --no-same-owner -xf -
chmod -R go+rX "$operation/release"
[ -f "$operation/release/deploy/docker-compose.yml" ] || die "The release copy is incomplete."
printf '%s\n' "$new_version" > "$operation/version"
printf '%s\n' "$old_version" > "$operation/old-version"
date -u +%Y%m%d-%H%M%S > "$operation/stamp"
exec bash "$operation/update-steps.sh" begin
