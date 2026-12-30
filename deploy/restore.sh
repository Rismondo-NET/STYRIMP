#!/usr/bin/env bash
# Restores a STYRIMP database backup and, optionally, uploaded files and client credentials.
#
#   sudo ./deploy/restore.sh /opt/styrimp/backups/styrimp-db-<stamp>.dump [/opt/styrimp/backups/styrimp-storage-<stamp>.tar.gz] [--yes]
#   sudo ./deploy/restore.sh --recover     # after a power cut during a restore
#   --without-copy                         # restore an old backup without checksums although the current data cannot be copied
#
# The backup is restored next to the current data while STYRIMP keeps running. Only a complete copy takes
# its place, and the current data stays until STYRIMP answers with the restored one.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shellcheck source=deploy/lib.sh
. "$SCRIPT_DIR/lib.sh"

db_dump=""
storage_archive=""
credentials_archive=""
assume_yes=0
recover_only=0
without_copy=0
while [ $# -gt 0 ]; do
  case "$1" in
    --recover) recover_only=1; shift ;;
    --yes) assume_yes=1; shift ;;
    --without-copy) without_copy=1; shift ;;
    --client-secrets) credentials_archive="${2:?--client-secrets needs an archive}"; shift 2 ;;
    -h|--help) echo "Usage: sudo $0 <db.dump> [storage.tar.gz] [--client-secrets credentials.tar.gz] [--yes] [--without-copy]"; echo "       sudo $0 --recover"; exit 0 ;;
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
restoring=1
lock_maintenance

# Keep Compose progress off the terminal. Never capture database, archive or credential streams.
export COMPOSE_PROGRESS=quiet COMPOSE_IGNORE_ORPHANS=true
first_output=1
private_step() {
  local -a codes=(0 0)
  local details="$STYRIMP_PRIVATE/restore-private.log"
  # Keep reading if the log cannot be written. The log must never decide whether a step succeeds.
  "$@" 2>&1 | {
    written=0
    /usr/bin/python3 -I -B -c '
import signal, sys
signal.signal(signal.SIGINT, signal.SIG_IGN)
signal.signal(signal.SIGHUP, signal.SIG_IGN)
sys.path.insert(0, sys.argv[1])
try:
    import installer
    installer.restore_output(sys.argv[2] == "1")
except Exception as error:
    sys.exit(f"Private log: {type(error).__name__}")
' "$SCRIPT_DIR" "$first_output" || written=1
    cat > /dev/null
    exit "$written"
  } || codes=("${PIPESTATUS[@]}")
  if [ "${codes[1]}" -ne 0 ]; then
    warn "Could not keep the private output in $details. The restore continues without it."
  else
    first_output=0
    if [ "${codes[0]}" -ne 0 ]; then
      warn "Private command output (do not share): $details"
      cat "$details" >&2 || true
    fi
  fi
  return "${codes[0]}"
}

db="$(env_value POSTGRES_DB)"
user="$(env_value POSTGRES_USER)"
staged="styrimp_restore_new"
kept="styrimp_restore_old"
[ "$db" != "$staged" ] && [ "$db" != "$kept" ] || die "The database name '$db' is reserved for restoring."
journal="$STYRIMP_PRIVATE/restore-journal"

# stage: only copies exist. swap: current data is being replaced, go back. commit: the restored data counts, go forward.
# Then follow whether there was a database before ("database" or "missing") and the volumes this restore replaces,
# so recovery never touches anything else.
record() {
  printf '%s\n' "$1" > "$journal.new"
  sync -f "$STYRIMP_PRIVATE"
  mv -f "$journal.new" "$journal"
  sync -f "$STYRIMP_PRIVATE"
}

# Statements come from standard input, names as psql variables.
sql() {
  { echo "SET client_min_messages = warning;"; cat; } | compose exec -T postgres psql -X -q -tA -v ON_ERROR_STOP=1 -v db="$db" -v new="$staged" -v old="$kept" -U "$user" -d "${1:-postgres}"
}

disconnect="SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE datname IN (:'db', :'new', :'old') AND pid <> pg_backend_pid() \g /dev/null"

swap_database() {
  sql <<SQL
SELECT EXISTS (SELECT 1 FROM pg_database WHERE datname = :'db') AS live \gset
BEGIN;
$disconnect
\if :live
ALTER DATABASE :"db" RENAME TO :"old";
\endif
ALTER DATABASE :"new" RENAME TO :"db";
COMMIT;
SQL
}

undo_database() {
  sql <<SQL
SELECT '$before' = 'missing' AND EXISTS (SELECT 1 FROM pg_database WHERE datname = :'db') AS missing \gset
SELECT EXISTS (SELECT 1 FROM pg_database WHERE datname = :'old') AS swapped,
       EXISTS (SELECT 1 FROM pg_database WHERE datname = :'db') AS live \gset
\if :swapped
DROP DATABASE IF EXISTS :"new" WITH (FORCE);
BEGIN;
$disconnect
\if :live
ALTER DATABASE :"db" RENAME TO :"new";
\endif
ALTER DATABASE :"old" RENAME TO :"db";
COMMIT;
\elif :missing
SELECT EXISTS (SELECT 1 FROM pg_database WHERE datname = :'new') AS waiting \gset
\if :waiting
\else
$disconnect
ALTER DATABASE :"db" RENAME TO :"new";
\endif
\endif
DROP DATABASE IF EXISTS :"new" WITH (FORCE);
SQL
}

# These steps run with errexit, so each one stands alone instead of in a && list.
# Uploaded files and credentials live in volumes. Copies stay inside the same volume, so replacing is only renaming.
own="! -name .restore-new ! -name .restore-old ! -name .restore-moved ! -name client-secrets.lock"
store_stage='umask 077; mkdir .restore-new; tar -xzf - --no-same-owner --exclude=./client-secrets.lock --exclude="./.restore-*" -C .restore-new; sync'
store_swap="[ -d .restore-new ]; [ ! -e .restore-moved ]; mkdir .restore-old
  find . -mindepth 1 -maxdepth 1 $own -exec mv -t .restore-old {} +
  sync; : > .restore-moved; sync
  find .restore-new -mindepth 1 -maxdepth 1 ! -name client-secrets.lock -exec mv -t . {} +; sync"
# Without the marker the entries in place are still the original ones. Each step is on disk before the next one relies on it.
store_undo="if [ -e .restore-moved ]; then find . -mindepth 1 -maxdepth 1 $own -exec rm -rf {} +; sync; rm .restore-moved; sync; fi
  if [ -d .restore-old ]; then find .restore-old -mindepth 1 -maxdepth 1 -exec mv -t . {} +; rmdir .restore-old; fi
  rm -rf .restore-new; sync"
store_drop='rm -rf .restore-new; sync'
store_finish='rm -rf .restore-moved .restore-old .restore-new; sync'
store_unused='for name in .restore-new .restore-old .restore-moved; do [ ! -e "$name" ] || exit 1; done'
in_storage() { compose run --rm --no-deps -T --entrypoint sh api -ec 'cd "${STORAGE_ROOT:?}"; eval "$1"' sh "$1"; }
# The API writes credentials under this lock. The web server reads the store through its group.
in_credentials() {
  # shellcheck disable=SC2016
  compose run --rm --no-deps -T --entrypoint sh api -ec \
    'umask 077; cd "${CLIENT_SECRETS_ROOT:?}"; exec flock -x -w 30 client-secrets.lock sh -ec "$1"' sh "$1"
}
has_credentials() { grep -q 'client_secrets:' "$STYRIMP_INSTALL_ROOT/current/deploy/docker-compose.yml"; }
in_transaction() { [ "${STYRIMP_IN_TRANSACTION:-}" = 1 ]; }
# Runs one step in every volume named in $parts. The rollback of an update names none.
parts=""
before=database
in_stores() {
  local part
  for part in $parts; do "in_$part" "$1" || return 1; done
}

# Jobs and device changes stay off and nothing restarts by itself while the restored data can still go back.
trial() {
  local restore_trial="$SCRIPT_DIR/update-trial.yml"
  compose "$@"
}

start_platform() {
  compose up -d
  private_step wait_ready "$STYRIMP_INSTALL_ROOT/current" 300 /dev/stderr
}

recover() {
  local phase
  read -r phase before parts < "$journal"
  case "$phase" in
    stage)
      printf 'DROP DATABASE IF EXISTS :"new" WITH (FORCE);\n' | sql
      in_stores "$store_drop"
      ;;
    swap)
      if ! in_transaction; then compose stop -t 60 caddy web api; fi
      undo_database
      in_stores "$store_undo"
      # Without a database there was nothing to run.
      if ! in_transaction && [ "$before" != missing ]; then start_platform; fi
      ;;
    commit)
      printf 'DROP DATABASE IF EXISTS :"old" WITH (FORCE);\n' | sql
      in_stores "$store_finish"
      if ! in_transaction; then
        start_platform
        log "Customer access is paused. Review with sudo $SCRIPT_DIR/access.sh status, then use sudo $SCRIPT_DIR/access.sh open --all or open --customer <tenant-id>."
      fi
      ;;
    *) die "Unknown restore phase. See docs/INSTALL.md." ;;
  esac
  rm -f "$journal"
  sync -f "$STYRIMP_PRIVATE"
}

say_previous() {
  if [ "$before" = missing ]; then echo "There was no database before this restore. Uploaded files and credentials are unchanged. STYRIMP needs a successful restore."
  else echo "$1"; fi
}

if [ -e "$journal" ]; then
  if ! in_transaction && [ "$recover_only" -ne 1 ]; then die "A restore was interrupted. Run: sudo $0 --recover"; fi
  read -r phase _ < "$journal"
  recover
  if [ "$recover_only" -eq 1 ]; then
    if [ "$phase" = commit ]; then log "The restored data is in use."; else log "$(say_previous "The data from before the restore is in use.")"; fi
    exit 0
  fi
elif [ "$recover_only" -eq 1 ]; then
  die "There is no interrupted restore."
fi

[ -f "$db_dump" ] || die "Database backup not found: ${db_dump:-<none>}"
[ -z "$storage_archive" ] || [ -f "$storage_archive" ] || die "Storage archive not found: $storage_archive"
[ -z "$credentials_archive" ] || [ -f "$credentials_archive" ] || die "Credential archive not found: $credentials_archive"
if [ -n "$credentials_archive" ]; then
  validate_client_secrets_key "$(env_value CLIENT_SECRETS_ENCRYPTION_KEY)"
  has_credentials || die "This installed release does not support encrypted credentials."
fi

if [ -n "$storage_archive" ]; then parts="storage"; fi
if [ -n "$credentials_archive" ]; then parts="$parts credentials"; fi

if [ "$assume_yes" -ne 1 ]; then
  echo "The current data is replaced for good once the restored data works. Run backup.sh first if you may need it again."
  read -rp "Replace database '$db'${storage_archive:+ and all uploaded files}${credentials_archive:+ and runtime client credentials} with the backup? Type 'restore' to continue: " answer
  [ "$answer" = "restore" ] || die "Cancelled."
fi

# Transaction rollback never recreates PostgreSQL and must work offline.
if ! in_transaction; then
  ensure_runtime_images "$STYRIMP_INSTALL_ROOT/current"
  # A running database is not restarted before the backup has been checked.
  compose up -d --no-deps --no-recreate --wait postgres
fi

log "Reading the backup"
damaged() { die "$1 is damaged or incomplete. Nothing was changed. Use another backup."; }
unproven=""
# backup.sh writes checksums next to the archives. Without them a changed byte can go unnoticed.
for archive in "$db_dump" "$storage_archive" "$credentials_archive"; do
  [ -n "$archive" ] || continue
  name="$(basename "$archive")"
  expected=""
  if [[ "$name" =~ -([0-9]{8}-[0-9]{6})\. ]] && [ -f "$(dirname "$archive")/styrimp-checksums-${BASH_REMATCH[1]}.sha256" ]; then
    expected="$(awk -v name="$name" '$2 == name { print $1 }' "$(dirname "$archive")/styrimp-checksums-${BASH_REMATCH[1]}.sha256")"
    # An unreadable checksum file is damage too.
    [ -n "$expected" ] || damaged "The checksum file for $archive"
  fi
  if [ -z "$expected" ]; then unproven="$unproven $name"
  elif [ "$(sha256sum < "$archive")" != "$expected  -" ]; then damaged "$archive"; fi
done
size=0
for archive in "$storage_archive" "$credentials_archive"; do
  [ -n "$archive" ] || continue
  tar -tzf "$archive" > /dev/null 2>&1 || damaged "$archive"
  size=$((size + $(gzip -dc "$archive" | wc -c)))
done
compose exec -T postgres pg_restore --file=/dev/null < "$db_dump" > /dev/null 2>&1 || damaged "$db_dump"

# Recovery removes and renames these names. They must belong to this restore only.
found="$(sql <<< "SELECT count(*) FROM pg_database WHERE datname IN (:'new', :'old')")" || found=""
[ "$found" = 0 ] && in_stores "$store_unused" \
  || die "Data of another restore is still present: the database $staged or $kept, or .restore- entries in a volume. Nothing was changed. See Restore safely in docs/INSTALL.md."

copy=""
found="$(sql <<< "SELECT count(*) FROM pg_database WHERE datname = :'db'")" || found=""
case "$found" in
  0) before=missing ;;
  1) before=database ;;
  *) die "PostgreSQL did not answer. Nothing was changed. Try again." ;;
esac
if ! in_transaction; then
  mib() { echo $(($1 >> 20)); }
  live="$(sql <<< "SELECT coalesce((SELECT pg_database_size(datname) FROM pg_database WHERE datname = :'db'), 0)")"
  dump_size=$(($(stat -c %s "$db_dump") * 5))
  need=$((size + (live > dump_size ? live : dump_size) + (512 << 20)))
  if [ -n "$unproven" ] && [ "$without_copy" -ne 1 ] && [ "$before$parts" != missing ]; then
    (umask 077; mkdir -p "$STYRIMP_INSTALL_ROOT/backups")
    copy="$STYRIMP_INSTALL_ROOT/backups/before-restore-$(date -u +%Y%m%d-%H%M%S)"
    need=$((need + live + $(in_storage 'du -sk .' | awk '{ print $1 }') * 1024))
    free=$(($(df -Pk "$STYRIMP_INSTALL_ROOT/backups" | awk 'END { print $4 }') * 1024))
    [ "$free" -ge "$need" ] || die "About $(mib "$need") MiB of free disk space are needed for the copies, but only $(mib "$free") MiB are free. Nothing was changed."
  fi
  # An estimate. Running out of space later still leaves the current data in use.
  free=$(($(compose exec -T postgres df -Pk /var/lib/postgresql | awk 'END { print $4 }') * 1024))
  for part in $parts; do
    space=$(($("in_$part" 'df -Pk .' | awk 'END { print $4 }') * 1024))
    [ "$space" -ge "$((size + (64 << 20)))" ] || die "About $(mib "$((size + (64 << 20)))") MiB of free disk space are needed in the volume for $part, but only $(mib "$space") MiB are free. Nothing was changed."
  done
  [ "$free" -ge "$need" ] || die "About $(mib "$need") MiB of free disk space are needed for a second copy, but only $(mib "$free") MiB are free. Nothing was changed."
fi

if [ -n "$copy" ]; then
  warn "No checksum for$unproven. Backups of version 0.4.2 and earlier have none, so damage may stay unnoticed."
  log "Keeping a copy of the current data in $copy"
  umask 077
  # Never reuse a folder. It could hold the copy of an earlier restore.
  mkdir "$copy" || die "The folder for the copy could not be created. Nothing was changed. Try again."
  # An if would switch off errexit inside the function.
  set +e
  (set -e; write_backup_set "$copy" "${copy##*before-restore-}" "$before"; sync -f "$copy")
  code=$?
  set -e
  if [ "$code" -ne 0 ]; then
    rm -rf "$copy"
    die "The current data could not be copied. Nothing was changed. If it is lost anyway, add --without-copy."
  fi
fi

# From here every way out, also Ctrl+C or a lost SSH connection, puts the previous data back.
finish() {
  local code=$?
  trap - EXIT
  trap '' INT TERM HUP
  if [ "$code" -ne 0 ] && [ -e "$journal" ]; then
    if grep -q '^commit' "$journal"; then
      warn "The restored data is in use, but the last steps did not finish. Correct the problem, then run: sudo $0 --recover"
      exit "$code"
    fi
    warn "The restore failed. Keeping the previous data."
    set +e
    (set -e; recover)
    if [ $? -eq 0 ]; then warn "$(say_previous "The previous data is unchanged and in use.")"
    else warn "The previous data is safe, but STYRIMP is not running with it yet. Correct the problem, then run: sudo $0 --recover"; fi
  fi
  exit "$code"
}
record "stage $before $parts"
trap finish EXIT
trap 'exit 130' INT TERM HUP

log "Restoring a copy of the database next to the current one"
sql <<'SQL'
CREATE DATABASE :"new" OWNER :"USER";
SQL
# Restore into the empty copy without --create. Database settings from the source must stay inactive.
compose exec -T postgres pg_restore -U "$user" -d "$staged" --no-owner --no-privileges --exit-on-error < "$db_dump"
sql "$staged" <<< 'SELECT 1 / count(*) FROM "__EFMigrationsHistory"; SELECT count(*) FROM customers' > /dev/null 2>&1 \
  || die "This is not a STYRIMP database backup."
if [ -n "$storage_archive" ]; then
  log "Unpacking uploaded files next to the current ones"
  in_storage "$store_stage" < "$storage_archive"
fi
if [ -n "$credentials_archive" ]; then
  log "Unpacking encrypted client credentials (use the key from the matching env backup)"
  in_credentials "$store_stage
    find .restore-new -mindepth 1 -type d -exec chmod 2750 {} +; find .restore-new -type f -exec chmod 640 {} +; chmod 2750 .; sync" < "$credentials_archive"
  # shellcheck disable=SC2016
  secrets_root="$(compose run --rm --no-deps -T --entrypoint sh api -ec 'printf %s "${CLIENT_SECRETS_ROOT:?}"')"
  compose run --rm --no-deps -T -e "CLIENT_SECRETS_ROOT=$secrets_root/.restore-new" api --client-secrets check \
    || die "The client credentials or accounting token in $credentials_archive cannot be read with the key in $STYRIMP_ENV_FILE. Set CLIENT_SECRETS_ENCRYPTION_KEY from the matching env backup, then restore again."
fi

if ! in_transaction; then
  log "Bringing the copy to the installed version"
  # Only the isolated copy is a staged restore. A failed update takes the separate rollback path.
  warn "After restore, staff need the acct access token claim in STYRIMP - MSP. Customers must sign in through their organisation."
  # Bind the restore marker to the app from this backup. Only the staged copy may be changed.
  credentials_env=()
  if [ -n "$credentials_archive" ]; then
    credentials_env=(-e "CLIENT_SECRETS_ROOT=$secrets_root/.restore-new" -e STYRIMP_RESTORE_CREDENTIALS=1)
  fi
  POSTGRES_DB="$staged" private_step trial run --rm --no-deps -T "${credentials_env[@]}" -e STYRIMP_STAGED_RESTORE=1 migrate --migrate --stage-restore
elif [ "$before" = database ]; then
  # Rollback replaces this installation's own database. Copy only its matching restart
  # allowance from the live database, never settings from the dump or an upgrade event.
  mode=check
  if [ -f "$SCRIPT_DIR/check-staff" ]; then mode="$(cat "$SCRIPT_DIR/check-staff")"; fi
  staff_activation_query "$mode" -v staged="$staged" <<'SQL' || die "Could not preserve the restart settings. Check database access and resume the update."
SELECT format('ALTER DATABASE %I SET styrimp.restored_msp = %L', :'staged', binding)
FROM (SELECT lower(concat_ws('/', :'client', :'tenant', nullif(:'generation', ''))) AS binding) AS configured
WHERE current_setting('styrimp.restored_msp', true) = binding
  AND pg_input_is_valid(:'client', 'uuid') AND pg_input_is_valid(:'tenant', 'uuid')
\gexec
SQL
fi

record "swap $before $parts"
log "Replacing the current data"
if in_transaction; then compose stop web api; else compose stop -t 60 caddy web api; fi
swap_database
if [ -n "$storage_archive" ]; then in_storage "$store_swap"; fi
if [ -n "$credentials_archive" ]; then in_credentials "$store_swap"; fi

if ! in_transaction; then
  log "Checking STYRIMP with the restored data"
  # The reverse proxy stays stopped, so nobody can work in data that may still go back.
  trial up -d --no-deps api web
  private_step compose run --rm --no-deps -T --entrypoint sh caddy -ec '
    for attempt in $(seq 1 60); do
      if wget -T 5 -qO /dev/null http://api:8080/health/ready && wget -T 5 -qO /dev/null http://web:3000/login; then exit 0; fi
      sleep 5
    done
    exit 1'
  if [ -n "$credentials_archive" ]; then
    # shellcheck disable=SC2016
    trial run --rm --no-deps -T --entrypoint sh web -ec 'cd "${CLIENT_SECRETS_ROOT:?}"; for file in client-secrets.json customer-app.json app-replacements.json msp-app.json; do [ ! -e "$file" ] || cat "$file" > /dev/null; done'
  fi
fi

record "commit $before $parts"
recover
# The updater journals the end of restoration before re-opening the old stack.
if in_transaction; then exit 0; fi
log "Restore complete"
if [ -n "$copy" ]; then log "The data from before the restore is kept in $copy. Delete it when STYRIMP works as expected."; fi
