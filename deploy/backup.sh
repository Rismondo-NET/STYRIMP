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
db="$(env_value POSTGRES_DB)"
user="$(env_value POSTGRES_USER)"
umask 077
export STYRIMP_INSTALL_ROOT STYRIMP_BACKUP_STAMP="$stamp"
python3 -I "$SCRIPT_DIR/backups.py" preflight

# Capture credentials under the same flock used by .NET FileShare.None.
# Do this before pg_dump so the database snapshot includes their prepare audit.
if grep -q 'client_secrets:' "$STYRIMP_INSTALL_ROOT/current/deploy/docker-compose.yml"; then
  log "Backing up encrypted client credentials"
  compose run --rm --no-deps -T --entrypoint sh api -c \
    'umask 077; exec flock -x -w 30 "${CLIENT_SECRETS_ROOT:?}"/client-secrets.lock tar --exclude=./client-secrets.lock -czf - -C "${CLIENT_SECRETS_ROOT:?}" .' \
    > "$backup_dir/styrimp-client-secrets-$stamp.tar.gz"
  tar -tzf "$backup_dir/styrimp-client-secrets-$stamp.tar.gz" >/dev/null
fi

log "Backing up database '$db'"
compose exec -T postgres pg_dump -U "$user" -d "$db" -Fc > "$backup_dir/styrimp-db-$stamp.dump"

log "Backing up uploaded files"
compose run --rm --no-deps -T --entrypoint sh api -c 'exec tar -czf - -C "${STORAGE_ROOT:?}" .' \
  > "$backup_dir/styrimp-storage-$stamp.tar.gz"

tar -tzf "$backup_dir/styrimp-storage-$stamp.tar.gz" >/dev/null
compose exec -T postgres pg_restore --file=/dev/null < "$backup_dir/styrimp-db-$stamp.dump"
cat "$STYRIMP_ENV_FILE" > "$backup_dir/styrimp-env-$stamp.env"
cmp -s "$STYRIMP_ENV_FILE" "$backup_dir/styrimp-env-$stamp.env"
sync -f "$backup_dir"
python3 -I "$SCRIPT_DIR/backups.py" finalize

log "Backup written to $backup_dir (styrimp-*-$stamp.*)"
