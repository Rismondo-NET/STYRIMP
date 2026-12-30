#!/usr/bin/env bash
# Private transaction driver, copied into .updater/operation before any downtime.
# A phase is durable BEFORE its side effects. Interruption before commit goes
# back, interruption at or after commit only goes forward.
set -euo pipefail
operation="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
# shellcheck source=deploy/lib.sh
. "$operation/lib.sh"
require_root
[ "$operation" = "$STYRIMP_PRIVATE/operation" ] || die "Run deploy/update.sh instead."
export STYRIMP_IN_TRANSACTION=1
journal="$STYRIMP_PRIVATE/journal"
version="$(cat "$operation/version")"
candidate="$operation/release"
destination="$STYRIMP_INSTALL_ROOT/releases/$version"
stamp="$(cat "$operation/stamp")"
export STYRIMP_BACKUP_STAMP="$stamp"

record_phase() {
  printf '%s\n' "$1" > "$journal.new"
  sync -f "$STYRIMP_PRIVATE"
  mv -f "$journal.new" "$journal"
  sync -f "$STYRIMP_PRIVATE"
  if [ "${STYRIMP_CONSOLE_UPDATE:-}" = 1 ]; then
    python3 -I "$STYRIMP_PRIVATE/updater.py" progress || warn "Progress is temporarily unavailable."
  fi
}

trial() {
  local trial_file="$operation/update-trial.yml"
  compose_in "$candidate" "$@"
}

trial_ready() {
  # 'run' does not publish service ports. The real reverse proxy stays stopped.
  trial run --rm --no-deps -T --entrypoint sh caddy -ec '
    for attempt in $(seq 1 60); do
      if wget -T 5 -qO /dev/null http://api:8080/health/ready &&
         wget -T 5 -qO /dev/null http://web:3000/login; then exit 0; fi
      sleep 5
    done
    exit 1'
}

# Keep the running version and the one before it. Names that are not a STYRIMP
# version are left alone, and so are backups, volumes and images of other software.
remove_old_versions() {
  local previous folder name repository tag
  previous="$(cat "$operation/old-version" 2> /dev/null)" || return 0
  # A rebuild with --force replaces nothing, so the previous version is not known.
  [ -n "$previous" ] && [ "$previous" != "$version" ] || return 0
  for folder in "$STYRIMP_INSTALL_ROOT"/releases/*; do
    name="$(basename "$folder")"
    name="${name%.previous}"
    if [ -L "$folder" ] || [ ! -d "$folder" ] || ! is_old_version "$name"; then continue; fi
    rm -rf -- "$folder"
  done
  for repository in styrimp-api styrimp-web skye-api skye-web; do
    while read -r tag; do
      if is_old_version "$tag"; then docker image rm "$repository:$tag" > /dev/null; fi
    done < <(docker image ls --format '{{.Tag}}' "$repository")
  done
  # Trial tags of the 0.2.0 updater. Nothing uses them any more.
  for repository in skye-api skye-web; do
    if [ -n "$(docker image ls -q "$repository:update-trial")" ]; then docker image rm "$repository:update-trial" > /dev/null; fi
  done
  docker builder prune -f --filter until=24h > /dev/null
}

is_old_version() {
  [[ "$1" =~ ^[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}(-dev\.[0-9a-f]{7,40})?$ ]] && [ "$1" != "$version" ] && [ "$1" != "$previous" ]
}

step() {
  case "$1" in
    build)
      if [ ! -f "$operation/images" ]; then
        trial build --pull api web
        # Stage changed dependencies now. PostgreSQL keeps running until
        # the administrator next recreates its container.
        ensure_runtime_images "$candidate"
      fi
      ;;
    drain) trial run --rm --no-deps -T api --update-ready ;;
    stop) compose stop -t 300 caddy web api ;;
    backup)
      "$operation/backup.sh"
      dump="$STYRIMP_INSTALL_ROOT/backups/styrimp-db-$stamp.dump"
      test -s "$dump"
      sync -f "$dump"
      sha256sum "$dump" > "$operation/database.sha256"
      ;;
    migrate) trial up --no-deps --force-recreate --exit-code-from migrate migrate ;;
    trial) trial up -d --no-deps --force-recreate api web ;;
    ready) trial_ready ;;
    commit)
      # No live tag, release link or version was changed during the trial.
      # Every operation below can be repeated after a power loss.
      if [ -d "$candidate" ]; then
        if [ -d "$destination" ]; then mv "$destination" "$operation/previous"; fi
        mv "$candidate" "$destination"
      fi
      for image in styrimp-api styrimp-web; do docker image tag "$image:update-trial" "$image:$version"; done
      # The 0.2.0 service reads only the earlier key. Replace it first, or it cannot resume after a power loss.
      if [ -f "$STYRIMP_PRIVATE/updater.py" ] && ! grep -q STYRIMP_VERSION "$STYRIMP_PRIVATE/updater.py"; then
        install -m 0700 "$operation/updater.py" "$STYRIMP_PRIVATE/updater.py.new"
        sync -f "$STYRIMP_PRIVATE/updater.py.new"
        mv -f "$STYRIMP_PRIVATE/updater.py.new" "$STYRIMP_PRIVATE/updater.py"
      fi
      set_env_value STYRIMP_VERSION "$version"
      ln -sfn "releases/$version" "$STYRIMP_INSTALL_ROOT/current.new"
      mv -Tf "$STYRIMP_INSTALL_ROOT/current.new" "$STYRIMP_INSTALL_ROOT/current"
      ;;
    restore)
      trial stop -t 300 web api migrate
      sha256sum --check --status "$operation/database.sha256"
      "$operation/restore.sh" "$STYRIMP_INSTALL_ROOT/backups/styrimp-db-$stamp.dump" --yes
      touch "$operation/restored"
      ;;
    start|restart)
      # Resuming after the stack was already opened must not interrupt new work.
      # Compose recreates changed services and leaves matching ones running.
      # Migrations have already run or the original database has been restored.
      compose up -d --no-deps api web caddy
      wait_ready "$STYRIMP_INSTALL_ROOT/current" 300
      ;;
    refresh)
      refresh_updater
      rm -rf "$operation/previous"
      # Best effort: only layers of replaced images that no tag refers to.
      docker image prune -f > /dev/null || warn "Old image layers were not removed."
      remove_old_versions || warn "Old versions were not removed completely."
      ;;
    *) die "Unknown update phase. Check the recovery instructions." ;;
  esac
}

# Each step runs with errexit in a separate shell. A failed command in a
# compound step must never be swallowed by an 'if' or '||' in the driver.
if [ "$1" = step ]; then step "$2"; exit; fi

abort_update() {
  printf '%s\n' "$1" > "$operation/failure"
  case "$1" in
    build|drain|staff_membership) record_phase failed ;;
    stop|backup) record_phase restart ;;
    migrate|trial|ready) record_phase restore ;;
    *) die "The update needs recovery. Run deploy/update.sh --resume after correcting the problem." ;;
  esac
}

if [ "$1" = begin ]; then
  record_phase build
elif [ "$1" = resume ]; then
  phase="$(cat "$journal")"
  case "$phase" in
    build|drain|stop|backup|migrate|trial|ready) abort_update "$phase" ;;
  esac
else
  die "Unknown transaction command."
fi

while :; do
  phase="$(cat "$journal")"
  case "$phase" in
    complete|failed) break ;;
    build) next=drain ;;
    drain)
      # Building can take hours. Recheck before the drain marks the database for migration.
      if [ -f "$operation/check-staff" ] && ! staff_confirmed "$(cat "$operation/check-staff")"; then
        abort_update staff_membership
        continue
      fi
      # All device mutations and executing jobs share this Linux file lock.
      # Hold it exclusively through the last database check and shutdown.
      exec 8<"$STYRIMP_INSTALL_ROOT/update/work.lock"
      if ! flock -n -x 8; then abort_update drain; continue; fi
      next=stop ;;
    stop) next=backup ;;
    backup) next=migrate ;;
    migrate) next=trial ;;
    trial) next=ready ;;
    ready) next=commit ;;
    commit) next=start ;;
    start) next=refresh ;;
    refresh) next=complete ;;
    restore) next=restart ;;
    restart) next=failed ;;
    *) die "Unknown journal phase. See docs/INSTALL.md." ;;
  esac
  log "Update step: $phase"
  if bash "$operation/update-steps.sh" step "$phase"; then
    record_phase "$next"
  else
    abort_update "$phase"
  fi
  if [ "$phase" = stop ]; then exec 8<&-; fi
done
if [ "${STYRIMP_CONSOLE_UPDATE:-}" != 1 ]; then
  rm -f "$journal"
  sync -f "$STYRIMP_PRIVATE"
fi
if [ "$phase" = failed ]; then
  failure="$(cat "$operation/failure")"
  if [ "$failure" = staff_membership ]; then warn "The update stopped at the staff check. The previous version is still active."; exit 42; fi
  die "The update failed during $failure. The previous version is still active."
fi
log "STYRIMP $version is running at $(env_value STYRIMP_PUBLIC_URL)"
