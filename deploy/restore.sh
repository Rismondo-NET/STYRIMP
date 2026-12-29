#!/usr/bin/env bash
# Restores a STYRIMP database backup and, optionally, uploaded files.
# The current database contents are replaced.
#
#   sudo ./deploy/restore.sh /opt/styrimp/backups/styrimp-db-<stamp>.dump [/opt/styrimp/backups/styrimp-storage-<stamp>.tar.gz] [--yes]
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=deploy/lib.sh
. "$SCRIPT_DIR/lib.sh"

db_dump=""
storage_archive=""
credentials_archive=""
assume_yes=0
while [ $# -gt 0 ]; do
  case "$1" in
    --yes) assume_yes=1; shift ;;
    --client-secrets) credentials_archive="${2:?--client-secrets needs an archive}"; shift 2 ;;
    -h|--help) echo "Usage: sudo $0 <db.dump> [storage.tar.gz] [--client-secrets credentials.tar.gz] [--yes]"; exit 0 ;;
    --*) die "Unknown option: $1" ;;
    *)
      if [ -z "$db_dump" ]; then db_dump="$1"
      elif [ -z "$storage_archive" ]; then storage_archive="$1"
      else die "Unexpected argument: $1"; fi
      shift ;;
  esac
done

require_root
require_docker
require_installed
lock_maintenance
[ -f "$db_dump" ] || die "Database backup not found: ${db_dump:-<none>}"
[ -z "$storage_archive" ] || [ -f "$storage_archive" ] || die "Storage archive not found: $storage_archive"

[ -z "$credentials_archive" ] || [ -f "$credentials_archive" ] || die "Credential archive not found: $credentials_archive"
if [ -n "$credentials_archive" ]; then
  validate_client_secrets_key "$(env_value CLIENT_SECRETS_ENCRYPTION_KEY)"
  grep -q 'client_secrets:' "$STYRIMP_INSTALL_ROOT/current/deploy/docker-compose.yml" \
    || die "This installed release does not support encrypted credentials."
fi

db="$(env_value POSTGRES_DB)"
user="$(env_value POSTGRES_USER)"

if [ "$assume_yes" -ne 1 ]; then
  read -rp "Replace database '$db'${storage_archive:+ and all uploaded files}${credentials_archive:+ and runtime client credentials} with the backup? Type 'restore' to continue: " answer
  [ "$answer" = "restore" ] || die "Cancelled."
fi

# Transaction rollback never recreates PostgreSQL and must work offline.
if [ "${STYRIMP_IN_TRANSACTION:-}" != 1 ]; then
  ensure_runtime_images "$STYRIMP_INSTALL_ROOT/current"
fi

log "Stopping the API and web server"
compose stop web api

log "Restoring database '$db'"
compose exec -T postgres psql -v ON_ERROR_STOP=1 -U "$user" -d postgres \
  -c "DROP DATABASE IF EXISTS \"$db\" WITH (FORCE);" \
  -c "CREATE DATABASE \"$db\" OWNER \"$user\";"
compose exec -T postgres pg_restore -U "$user" -d "$db" --no-owner --no-privileges --exit-on-error < "$db_dump"

if [ -n "$storage_archive" ]; then
  log "Restoring uploaded files"
  compose run --rm --no-deps -T --entrypoint sh api -c \
    'find "${STORAGE_ROOT:?}" -mindepth 1 -delete && tar -xzf - -C "${STORAGE_ROOT:?}"' < "$storage_archive"
fi

if [ -n "$credentials_archive" ]; then
  # The web server reads the store through its group. Set the modes here, whatever the archive or umask says.
  log "Restoring encrypted client credentials (use the key from the matching env backup)"
  compose run --rm --no-deps -T --entrypoint sh api -c \
    'umask 077; cd "${CLIENT_SECRETS_ROOT:?}" && exec flock -x -w 30 client-secrets.lock sh -c "find . -mindepth 1 ! -name client-secrets.lock -delete && chmod 2750 . && tar -xzf - --no-same-owner --exclude=./client-secrets.lock && find . -type d -exec chmod 2750 {} + && find . -type f ! -name client-secrets.lock -exec chmod 640 {} +"' < "$credentials_archive"
fi

# The updater journals the end of restoration before re-opening the old stack.
if [ "${STYRIMP_IN_TRANSACTION:-}" = 1 ]; then exit 0; fi

log "Starting the platform (pending migrations are applied first)"
compose up -d
wait_ready "$STYRIMP_INSTALL_ROOT/current" 300 || die "The platform did not become ready after the restore; check: docker compose logs"
log "Restore complete"
