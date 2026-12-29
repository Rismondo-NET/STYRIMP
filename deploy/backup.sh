#!/usr/bin/env bash
# Backs up the STYRIMP database, uploaded files and configuration.
#
#   sudo ./deploy/backup.sh            # writes to /opt/styrimp/backups, uses the retention set in the console
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=deploy/lib.sh
. "$SCRIPT_DIR/lib.sh"

host_alias BACKUP_KEEP
host_alias BACKUP_STAMP
KEEP="${STYRIMP_BACKUP_KEEP:-14}" # Optional host override, validated before any write.

require_root
require_docker
require_installed
lock_maintenance

backup_dir="$STYRIMP_INSTALL_ROOT/backups"
stamp="${STYRIMP_BACKUP_STAMP:-$(date -u +%Y%m%d-%H%M%S)}"
[[ "$stamp" =~ ^[0-9]{8}-[0-9]{6}$ && "$KEEP" =~ ^[1-9][0-9]{0,5}$ ]] || die "Use a positive backup retention count and valid timestamp."
umask 077
export STYRIMP_INSTALL_ROOT STYRIMP_BACKUP_STAMP="$stamp"
python3 -I "$SCRIPT_DIR/backups.py" preflight

write_backup_set "$backup_dir" "$stamp"
cat "$STYRIMP_ENV_FILE" > "$backup_dir/styrimp-env-$stamp.env"
cmp -s "$STYRIMP_ENV_FILE" "$backup_dir/styrimp-env-$stamp.env"
sync -f "$backup_dir"
python3 -I "$SCRIPT_DIR/backups.py" finalize

log "Backup written to $backup_dir (styrimp-*-$stamp.*)"
