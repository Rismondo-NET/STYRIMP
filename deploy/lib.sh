#!/usr/bin/env bash
# Shared helpers for the STYRIMP install, update, backup and restore scripts.

log()  { printf '\033[1;34m==>\033[0m %s\n' "$*"; }
warn() { printf '\033[1;33mwarning:\033[0m %s\n' "$*" >&2; }
die()  { printf '\033[1;31merror:\033[0m %s\n' "$*" >&2; exit 1; }

# Only accept the supported host overrides. Never print their values.
host_alias() {
  local key="STYRIMP_$1" old="SKYE_$1"
  if [[ -v "$old" ]]; then
    [[ ! -v "$key" || "${!key}" = "${!old}" ]] || die "Conflicting $key and $old. Supply one value."
    export "$key=${!old}"
    if [ "$1" != INSTALL_ROOT ]; then unset "$old"; fi
  fi
}

has_installation() {
  local item
  for item in skye.env styrimp.env .updater/install-journal current .deleting; do
    if [[ -e "$1/$item" || -L "$1/$item" ]]; then return 0; fi
  done
  return 1
}

host_alias INSTALL_ROOT
# The 0.2.0 service sets the earlier name when it resumes an update after a restart.
host_alias CONSOLE_UPDATE
if [[ ! -v STYRIMP_INSTALL_ROOT ]]; then
  STYRIMP_INSTALL_ROOT=/opt/styrimp
  if has_installation /opt/skye; then
    if has_installation /opt/styrimp; then die "Two installations found. Set STYRIMP_INSTALL_ROOT explicitly."; fi
    STYRIMP_INSTALL_ROOT=/opt/skye
  fi
fi
[ -n "$STYRIMP_INSTALL_ROOT" ] || die "Set STYRIMP_INSTALL_ROOT to an absolute path."
STYRIMP_PRIVATE="$STYRIMP_INSTALL_ROOT/.updater"
STYRIMP_PROJECT=styrimp
if [[ -e "$STYRIMP_INSTALL_ROOT/skye.env" || -L "$STYRIMP_INSTALL_ROOT/skye.env" || -e "$STYRIMP_PRIVATE/install-journal/skye.env" ]]; then
  STYRIMP_PROJECT=skye
fi
STYRIMP_ENV_FILE="$STYRIMP_INSTALL_ROOT/$STYRIMP_PROJECT.env"
# An interrupted update may resume with the previous release's saved scripts.
if [ "$STYRIMP_PROJECT" = skye ]; then export SKYE_INSTALL_ROOT="$STYRIMP_INSTALL_ROOT"; fi
unset UPDATE_GITHUB_TOKEN UPDATE_REPOSITORY trial_file restore_trial STYRIMP_CERT_STAGING

require_root() {
  [ "$(id -u)" -eq 0 ] || die "Run this script as root (for example with sudo)."
}

require_docker() {
  command -v docker >/dev/null 2>&1 || die "Docker Engine is not installed. Re-run install.sh with --install-docker, or see docs/INSTALL.md."
  docker compose version >/dev/null 2>&1 || die "The Docker Compose plugin ('docker compose') is not installed."
  docker info >/dev/null 2>&1 || die "The Docker daemon is not running. Start it with: systemctl enable --now docker"
}

# Only read literal official image tags, including the previous major-only tags.
ensure_runtime_images() {
  local repo image file="$1/deploy/docker-compose.yml"
  for repo in postgres caddy; do
    image="$(sed -nE "s/^    image: ($repo:[0-9][a-zA-Z0-9._-]*)$/\1/p" "$file")"
    [[ "$image" =~ ^$repo:[0-9][a-zA-Z0-9._-]*$ ]] || die "Check the $repo image tag in $file."
    if ! docker image inspect "$image" >/dev/null 2>&1; then
      docker pull "$image" || die "Cannot fetch $image. Check registry access or load the matching image before retrying."
    fi
  done
}

require_installed() {
  [ ! -e "$STYRIMP_PRIVATE/install-journal" ] || die "Finish the interrupted installation with deploy/install.sh first."
  [ -f "$STYRIMP_ENV_FILE" ] || die "STYRIMP is not installed in $STYRIMP_INSTALL_ROOT (missing $STYRIMP_ENV_FILE)."
  [ -L "$STYRIMP_INSTALL_ROOT/current" ] || die "Missing release link $STYRIMP_INSTALL_ROOT/current."
}

# Runs docker compose against the stack definition of a specific release directory.
compose_in() (
  local release_dir="$1" config="$STYRIMP_ENV_FILE"
  shift
  # The host-only source settings must never be available for Compose interpolation.
  if [ -f "$config" ] && grep -q '^UPDATE_' "$config"; then
    config="$(mktemp "$STYRIMP_INSTALL_ROOT/.compose.XXXXXX")" || exit 1
    trap 'rm -f "$config"' EXIT
    sed '/^UPDATE_/d' "$STYRIMP_ENV_FILE" > "$config" || exit 1
  fi
  # The trial must use the installation identity checked by the updater.
  unset AZURE_AD_CLIENT_ID AZURE_AD_TENANT_ID PARTNER_CENTER_TENANT_ID
  unset AZURE_AD_CLIENT_SECRET_EXPIRY PARTNER_CENTER_CLIENT_SECRET_EXPIRY CUSTOMER_PORTAL_CLIENT_SECRET_EXPIRY
  unset DEVICES_PROVIDER_WRITES_ENABLED BACKGROUND_JOBS_ENABLED CUSTOMER_PORTAL_CLIENT_ID CUSTOMER_PORTAL_CLIENT_SECRET
  local suffix
  for suffix in VERSION PUBLIC_URL EXTERNAL_HOSTNAME CUSTOMER_HOSTNAME HOSTNAME TLS CERT_DIR HTTP_PORT HTTPS_PORT; do
    unset "SKYE_$suffix" "STYRIMP_$suffix"
  done
  # The old release must see the old project and image tags until commit.
  # Never promote a legacy version to STYRIMP_VERSION on ordinary starts.
  if [ "$STYRIMP_PROJECT" = skye ] && [ -f "$release_dir/deploy/docker-compose.yml" ] && grep -q '^STYRIMP_' "$STYRIMP_ENV_FILE" &&
      ! grep -q 'STYRIMP_VERSION' "$release_dir/deploy/docker-compose.yml"; then
    for suffix in VERSION PUBLIC_URL EXTERNAL_HOSTNAME CUSTOMER_HOSTNAME HOSTNAME TLS CERT_DIR HTTP_PORT HTTPS_PORT; do
      if grep -q "^STYRIMP_$suffix=" "$STYRIMP_ENV_FILE"; then
        export "SKYE_$suffix=$(env_value "STYRIMP_$suffix")"
      fi
    done
  fi
  export STYRIMP_INSTALL_ROOT
  if [ "${STYRIMP_IN_TRANSACTION:-}" = 1 ] && [ -f "$STYRIMP_PRIVATE/operation/images" ]; then
    case "$1" in
      up) shift; set -- up --no-build --pull never "$@" ;;
    esac
  fi
  if [ -n "${trial_file:-}" ]; then
    export STYRIMP_VERSION=update-trial
    set -- -f "$trial_file" "$@"
  elif [ -n "${restore_trial:-}" ]; then
    set -- -f "$restore_trial" "$@"
  fi
  docker compose --project-name "$STYRIMP_PROJECT" --env-file "$config" -f "$release_dir/deploy/docker-compose.yml" "$@"
)

compose() {
  compose_in "$STYRIMP_INSTALL_ROOT/current" "$@"
}

# Prints a value from the installation environment without its surrounding single quotes.
env_value() {
  local key="$1"
  if [[ "$key" = STYRIMP_* ]] && ! grep -q "^$key=" "$STYRIMP_ENV_FILE"; then key="SKYE_${key#STYRIMP_}"; fi
  sed -n "s/^$key=//p" "$STYRIMP_ENV_FILE" | tail -n 1 | sed "s/^'//; s/'\$//"
}

# A helper of an earlier release may have saved the earlier name after this one. Never guess which value counts.
require_one_spelling() {
  local key
  while read -r key; do
    if grep -q "^SKYE_$key=" "$STYRIMP_ENV_FILE" &&
        [ "$(grep "^SKYE_$key=" "$STYRIMP_ENV_FILE" | tail -n 1 | cut -d= -f2-)" != "$(grep "^STYRIMP_$key=" "$STYRIMP_ENV_FILE" | tail -n 1 | cut -d= -f2-)" ]; then
      die "$STYRIMP_ENV_FILE has different values for STYRIMP_$key and SKYE_$key. Remove the wrong line."
    fi
  done < <(sed -n 's/^STYRIMP_\([A-Z_]*\)=.*/\1/p' "$STYRIMP_ENV_FILE")
}

# Replaces (or appends) KEY='value' in the installation environment.
set_env_value() {
  local key="$1" value="$2" tmp
  tmp="$(mktemp "$STYRIMP_ENV_FILE.XXXXXX")"
  sed "/^$key=/d; /^${key/#STYRIMP_/SKYE_}=/d" "$STYRIMP_ENV_FILE" > "$tmp"
  printf "%s='%s'\n" "$key" "$value" >> "$tmp"
  chmod 600 "$tmp"
  mv "$tmp" "$STYRIMP_ENV_FILE"
}

# Waits until the API reports ready and the web server answers, checked from inside the network.
wait_ready() {
  local release_dir="$1" timeout="${2:-240}" waited=0
  while [ "$waited" -lt "$timeout" ]; do
    if compose_in "$release_dir" exec -T caddy wget -qO- http://api:8080/health/ready >/dev/null 2>"${3:-/dev/null}" \
      && compose_in "$release_dir" exec -T caddy wget -qO /dev/null http://web:3000/login >/dev/null 2>"${3:-/dev/null}"; then
      return 0
    fi
    sleep 5
    waited=$((waited + 5))
  done
  return 1
}

require_hostname() {
  [[ "${!1}" =~ ^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?(\.[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?)+$ ]] \
    || die "$1 must be a fully qualified host name (got '${!1}')."
}

release_version() {
  tr -d '[:space:]' < "$1/VERSION"
}

# Installs the console certificate into $STYRIMP_INSTALL_ROOT/certs and prints Caddy's tls directive.
#   install_certificate internal
#   install_certificate pem CERT_FILE KEY_FILE
#   install_certificate pfx PFX_FILE              (password in STYRIMP_PFX_PASS)
# When STYRIMP_HOSTNAME is set, a certificate that does not cover it produces a warning.
install_certificate() {
  local mode="$1" cert_dir="${STYRIMP_CERT_STAGING:-$STYRIMP_INSTALL_ROOT/certs}"
  umask 077
  mkdir -p "$cert_dir"
  chmod 700 "$cert_dir"

  case "$mode" in
    internal)
      echo "internal"
      return 0
      ;;
    pem)
      [ -f "${2:-}" ] || die "Certificate file not found: ${2:-<none>}"
      [ -f "${3:-}" ] || die "Private key file not found: ${3:-<none>}"
      install -m 0600 "$2" "$cert_dir/tls.crt.new"
      install -m 0600 "$3" "$cert_dir/tls.key.new"
      ;;
    pfx)
      [ -f "${2:-}" ] || die "PFX file not found: ${2:-<none>}"
      command -v openssl >/dev/null 2>&1 || die "openssl is required to convert a PFX certificate."
      local pfx="$2"
      pfx_extract() {
        openssl pkcs12 "$@" -in "$pfx" -passin env:STYRIMP_PFX_PASS -nokeys -out "$cert_dir/tls.crt.new" \
          && openssl pkcs12 "$@" -in "$pfx" -passin env:STYRIMP_PFX_PASS -nocerts -nodes -out "$cert_dir/tls.key.new"
      }
      pfx_extract 2>/dev/null || pfx_extract -legacy 2>/dev/null || die "Could not read the PFX file (wrong password?)."
      chmod 600 "$cert_dir/tls.crt.new"
      chmod 600 "$cert_dir/tls.key.new"
      ;;
    *)
      die "Certificate mode must be internal, pem or pfx."
      ;;
  esac

  if command -v openssl >/dev/null 2>&1; then
    openssl x509 -in "$cert_dir/tls.crt.new" -noout 2>/dev/null || die "The certificate is not a valid PEM certificate."
    [ "$(openssl x509 -in "$cert_dir/tls.crt.new" -noout -pubkey | openssl sha256)" = \
      "$(openssl pkey -in "$cert_dir/tls.key.new" -pubout 2>/dev/null | openssl sha256)" ] \
      || die "The private key does not belong to the certificate."
    if [ -n "${STYRIMP_HOSTNAME:-}" ] && ! openssl x509 -in "$cert_dir/tls.crt.new" -noout -checkhost "$STYRIMP_HOSTNAME" | grep -q ' does match'; then
      warn "The certificate does not cover $STYRIMP_HOSTNAME; browsers will reject it."
    fi
  fi

  mv -f "$cert_dir/tls.crt.new" "$cert_dir/tls.crt"
  mv -f "$cert_dir/tls.key.new" "$cert_dir/tls.key"
  echo "/certs/tls.crt /certs/tls.key"
}

# An independent AES-256 key; callers must keep the returned value out of logs.
generate_client_secrets_key() {
  if command -v openssl >/dev/null 2>&1; then
    openssl rand -base64 32 | tr -d '\n'
  else
    head -c 32 /dev/urandom | base64 | tr -d '\n'
  fi
}

validate_client_secrets_key() {
  local credential_key="$1" decoded_size
  [[ "$credential_key" =~ ^[A-Za-z0-9+/]{43}=$ ]] \
    || die "CLIENT_SECRETS_ENCRYPTION_KEY must be a base64-encoded 32-byte key."
  decoded_size="$(printf '%s' "$credential_key" | base64 --decode 2>/dev/null | wc -c)" \
    || die "CLIENT_SECRETS_ENCRYPTION_KEY is invalid."
  [ "$decoded_size" -eq 32 ] || die "CLIENT_SECRETS_ENCRYPTION_KEY must decode to 32 bytes."
}

# Single writer for updates, restores, backups and host configuration changes.
lock_installation() {
  install -d -m 0700 "$STYRIMP_PRIVATE"
  exec 9>"$STYRIMP_PRIVATE/lock"
  flock -n 9 || die "Another operation is running. Wait for it to finish."
}

lock_maintenance() {
  if [ "${STYRIMP_IN_TRANSACTION:-}" != 1 ]; then
    lock_installation
    [ ! -e "$STYRIMP_PRIVATE/backup-journal" ] || die "Recover the backup first. See docs/INSTALL.md."
    [ ! -e "$STYRIMP_PRIVATE/journal" ] || die "An update needs recovery first. See docs/INSTALL.md."
    [ ! -e "$STYRIMP_PRIVATE/settings-journal" ] || die "Recover general settings first. See docs/INSTALL.md."
    [ ! -e "$STYRIMP_PRIVATE/certificate-journal" ] || die "Recover the certificate change first. See docs/INSTALL.md."
    [ "${restoring:-}" = 1 ] || [ ! -e "$STYRIMP_PRIVATE/restore-journal" ] || die "A restore was interrupted. Run restore.sh --recover first."
  fi
}

prepare_exchange() {
  install -d -m 0700 "$STYRIMP_PRIVATE"
  install -d -m 2750 -g 1654 "$STYRIMP_INSTALL_ROOT/update"
  install -d -m 0700 -o 1654 -g 1654 "$STYRIMP_INSTALL_ROOT/update/inbox"
  # Expose only the lock inode, read-only. API publishers take a shared
  # flock, the host installer and other maintenance take it exclusively.
  touch "$STYRIMP_PRIVATE/lock"
  chgrp --reference="$STYRIMP_INSTALL_ROOT/update" "$STYRIMP_PRIVATE/lock"
  chmod 0640 "$STYRIMP_PRIVATE/lock"
  if [ ! "$STYRIMP_PRIVATE/lock" -ef "$STYRIMP_INSTALL_ROOT/update/maintenance.lock" ]; then
    ln -f "$STYRIMP_PRIVATE/lock" "$STYRIMP_INSTALL_ROOT/update/maintenance.lock"
  fi
  local name
  for name in work queue; do
    touch "$STYRIMP_INSTALL_ROOT/update/$name.lock"
    chmod 640 "$STYRIMP_INSTALL_ROOT/update/$name.lock"
  done
}

# A new unit is enabled once. In particular a disabled daily timer stays disabled.
install_updater() {
  local source="$STYRIMP_INSTALL_ROOT/current/deploy" unit script first=0
  local roots="STYRIMP_INSTALL_ROOT=$STYRIMP_INSTALL_ROOT"
  if [ "$STYRIMP_PROJECT" = skye ]; then roots+=" SKYE_INSTALL_ROOT=$STYRIMP_INSTALL_ROOT"; fi
  [ -x /usr/bin/python3 ] && command -v systemctl >/dev/null && systemctl show --property=Version >/dev/null 2>&1 || return 1
  [[ "$STYRIMP_INSTALL_ROOT" =~ ^/[a-zA-Z0-9._/-]+$ ]] || return 1
  [ -e "$STYRIMP_PRIVATE/units-installed" ] || first=1
  # Never execute transaction scripts from a downloaded package before commit.
  for script in lib.sh update.sh update-steps.sh backup.sh restore.sh update-trial.yml updater.py certificate.py settings.py settings-apply.sh; do
    install -m 0700 "$source/$script" "$STYRIMP_PRIVATE/$script.new" || return 1
    mv -f "$STYRIMP_PRIVATE/$script.new" "$STYRIMP_PRIVATE/$script" || return 1
  done
  for unit in styrimp-updater.{service,path,timer} styrimp-{certificate,settings}.{service,path}; do
    sed -e "s|/opt/skye|$STYRIMP_INSTALL_ROOT|g" -e "/^\[Service\]/a Environment=$roots" \
      "$source/$unit" > "$STYRIMP_PRIVATE/$unit" || return 1
    install -m 0644 "$STYRIMP_PRIVATE/$unit" "/etc/systemd/system/$unit" || return 1
  done
  systemctl daemon-reload || return 1
  systemctl enable styrimp-updater.service || return 1
  systemctl enable --now styrimp-updater.path || return 1
  if ! { command -v openssl >/dev/null && systemctl enable styrimp-certificate.service \
    && systemctl enable --now styrimp-certificate.path && /usr/bin/python3 -I "$STYRIMP_PRIVATE/certificate.py" init; }; then
    rm -f "$STYRIMP_INSTALL_ROOT/update/certificate-host.json"
    warn "Certificate automation is unavailable. Check Python 3, OpenSSL and the certificate units."
  fi
  systemctl enable styrimp-settings.service || return 1
  systemctl enable --now styrimp-settings.path || return 1
  /usr/bin/python3 -I "$STYRIMP_PRIVATE/settings.py" init || return 1
  if [ "$first" = 1 ]; then
    systemctl enable --now styrimp-updater.timer || return 1
    touch "$STYRIMP_PRIVATE/units-installed" || return 1
  fi
  if [ "${STYRIMP_CONSOLE_UPDATE:-}" != 1 ]; then
    /usr/bin/python3 -I "$STYRIMP_PRIVATE/updater.py" init || return 1
  fi
}

refresh_updater() {
  export STYRIMP_INSTALL_ROOT
  if ! install_updater; then
    [ "${STYRIMP_CONSOLE_UPDATE:-}" != 1 ] || return 1
    rm -f "$STYRIMP_INSTALL_ROOT/update/backup-result.json" "$STYRIMP_INSTALL_ROOT/update/checks.json" "$STYRIMP_INSTALL_ROOT/update/settings-result.json" "$STYRIMP_INSTALL_ROOT/update/status.json" "$STYRIMP_INSTALL_ROOT/update/certificate-host.json"
    warn "Console updates are unavailable. Check Python 3 and systemd. Manual updates still work."
  fi
}

# Writes one backup set into a folder (without the database if there is none, "$3" = missing), notes its checksums and reads every archive to the end.
write_backup_set() {
  local folder="$1" stamp="$2" name
  local files=("styrimp-storage-$stamp.tar.gz")
  # Capture credentials under the same flock used by .NET FileShare.None.
  # Do this before pg_dump so the database snapshot includes their prepare audit.
  if grep -q 'client_secrets:' "$STYRIMP_INSTALL_ROOT/current/deploy/docker-compose.yml"; then
    log "Backing up encrypted client credentials"
    files+=("styrimp-client-secrets-$stamp.tar.gz")
    compose run --rm --no-deps -T --entrypoint sh api -c \
      'umask 077; exec flock -x -w 30 "${CLIENT_SECRETS_ROOT:?}"/client-secrets.lock tar --exclude=./client-secrets.lock -czf - -C "${CLIENT_SECRETS_ROOT:?}" .' \
      > "$folder/styrimp-client-secrets-$stamp.tar.gz"
  fi
  if [ "${3:-}" != missing ]; then
    log "Backing up database '$(env_value POSTGRES_DB)'"
    files+=("styrimp-db-$stamp.dump")
    compose exec -T postgres pg_dump -U "$(env_value POSTGRES_USER)" -d "$(env_value POSTGRES_DB)" -Fc > "$folder/styrimp-db-$stamp.dump"
    if grep -q 'access_record:' "$STYRIMP_INSTALL_ROOT/current/deploy/docker-compose.yml"; then
      name="styrimp-access-$stamp.json"
      # Atomic replacement makes this one complete revision. A lost volume must not prevent a database backup.
      # shellcheck disable=SC2016
      compose run --rm --no-deps -T --entrypoint sh api -ec 'file="${ACCESS_RECORD_ROOT:?}/current.json"; if [ -f "$file" ]; then cat "$file"; fi' > "$folder/$name" || : > "$folder/$name"
      if [ -s "$folder/$name" ]; then
        files+=("$name")
      else
        rm -f "$folder/$name"
        warn "No access record to copy. Run access.sh status before relying on this backup."
      fi
    fi
  fi
  log "Backing up uploaded files"
  compose run --rm --no-deps -T --entrypoint sh api -c 'exec tar -czf - -C "${STORAGE_ROOT:?}" .' \
    > "$folder/styrimp-storage-$stamp.tar.gz"
  (cd "$folder" && sha256sum "${files[@]}") > "$folder/styrimp-checksums-$stamp.sha256"
  for name in "${files[@]}"; do
    case "$name" in
      *.json) test -s "$folder/$name" ;;
      *.dump) compose exec -T postgres pg_restore --file=/dev/null < "$folder/$name" ;;
      *) tar -tzf "$folder/$name" > /dev/null ;;
    esac
  done
}

staff_query() {
  compose exec -T postgres psql -XqAt -v ON_ERROR_STOP=1 -U "$(env_value POSTGRES_USER)" -d "$(env_value POSTGRES_DB)" \
    -v tenant="$(env_value AZURE_AD_TENANT_ID)" -v client="$(env_value AZURE_AD_CLIENT_ID)" "$@" 2>/dev/null
}

# Inspect the installed credentials even when the API service is down. The two
# inspections come first: a missing image is never built or pulled, and a new empty
# volume never passes for the original. Compose 2.26 has no --pull for run.
app_metadata() {
  local image=styrimp-api
  grep -q '^STYRIMP_VERSION=' "$STYRIMP_ENV_FILE" || image=skye-api
  docker image inspect "$image:$(env_value STYRIMP_VERSION)" >/dev/null || return 1
  docker volume inspect "${STYRIMP_PROJECT}_client_secrets" >/dev/null || return 1
  compose run --rm --no-deps -T api --client-secrets "$@" </dev/null
}

# Only versions with the strict staff check can have a replacement. Read the
# installed image, never the candidate. A missing or unreadable result holds the update.
staff_activation_query() {
  local mode="$1" binding client generation="" activated="" uuid='[[:xdigit:]]{8}(-[[:xdigit:]]{4}){3}-[[:xdigit:]]{12}'
  shift
  client="$(env_value AZURE_AD_CLIENT_ID)"
  if [ "$mode" = later ] || [ "$mode" = status ]; then
    if [ "$mode" = status ]; then
      binding="$(app_metadata staff-binding --activated-at)" || return 1
    else
      binding="$(compose run --rm --no-deps -T api --client-secrets staff-binding </dev/null)" || return 1
    fi
    if [ "$binding" != installation ]; then
      if [ "$mode" = status ]; then
        activated="${binding##*/}"
        [[ "$activated" =~ ^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{7}Z$ ]] || return 1
        binding="${binding%/*}"
      fi
      [[ "$binding" =~ ^$uuid/$uuid$ ]] || return 1
      client="${binding%/*}"
      generation="${binding#*/}"
    fi
  fi
  staff_query -v client="$client" -v generation="$generation" -v activated="$activated" -v mode="$mode" "$@"
}

sign_in_inventory() {
  local result customers guests staff foreign app
  app="$(compose exec -T api sh -c '
    if [ -s "$CLIENT_SECRETS_ROOT/customer-app.json" ] || { [ -n "$CustomerPortal__ClientId" ] && [ -n "$CustomerPortal__ClientSecret" ]; }; then
      echo yes
    else echo no; fi' 2>/dev/null)" || app=unknown
  case "$app" in yes|no) ;; *) app=unknown ;; esac
  result="$(staff_query -v app="$app" <<'SQL'
BEGIN READ ONLY;
SET LOCAL statement_timeout = '10s';
WITH affected AS (
  SELECT c.id, count(*) AS accounts
  FROM customers c JOIN users u ON u.customer_id = c.id
  WHERE c.status = 'active' AND u.guest_suspended_at IS NULL
    AND c.tenant_id::uuid = u.home_tenant_id::uuid
    AND NOT EXISTS (SELECT FROM customer_identities i WHERE i.user_id = u.id AND (i.guest_key IS NULL OR i.guest_blocked))
    AND NOT EXISTS (SELECT FROM customer_identities i WHERE i.customer_id = c.id
        AND i.tenant_id = c.tenant_id::uuid AND i.status = 'approved' AND c.portal_sign_in_enabled AND :'app' <> 'no')
  GROUP BY c.id
)
SELECT count(*), coalesce(sum(accounts), 0),
       (SELECT count(*) FROM users WHERE customer_id IS NULL),
       (SELECT count(*) FROM users WHERE customer_id IS NULL AND home_tenant_id::uuid <> :'tenant'::uuid)
FROM affected;
COMMIT;
SQL
)" || return 1
  [[ "$result" =~ ^[0-9]+\|[0-9]+\|[0-9]+\|[0-9]+$ ]] || return 1
  IFS='|' read -r customers guests staff foreign <<< "$result"
  log "Customers relying on guest sign-in: $customers. Guest accounts: $guests. Customer app configured: $app."
  log "Staff records: $staff. Outside the partner tenant: $foreign. These accounts lose access."
  if [ "$staff" = "$foreign" ]; then warn "No staff record belongs to the partner tenant. Check administrator access before updating."; fi
}

staff_confirmed() {
  local proof tenant partner
  tenant="$(env_value AZURE_AD_TENANT_ID)"
  partner="$(env_value PARTNER_CENTER_TENANT_ID)"
  if [[ ! "$tenant" =~ ^[[:xdigit:]]{8}(-[[:xdigit:]]{4}){3}-[[:xdigit:]]{12}$ ||
        "${tenant,,}" != "${partner,,}" || "$tenant" = 00000000-0000-0000-0000-000000000000 ]]; then
    warn "The installed version is still running. Check AZURE_AD_TENANT_ID and PARTNER_CENTER_TENANT_ID in the installation environment. Both apps must use the same partner directory. See docs/APP-MSP.md before retrying."
    return 1
  fi
  proof="$(staff_activation_query "$1" <<'SQL'
BEGIN READ ONLY;
SET LOCAL statement_timeout = '10s';
SELECT EXISTS (
  SELECT FROM audit_events WHERE result = 'success'
    AND target_id IS NOT DISTINCT FROM nullif(:'generation', '')::uuid
    AND ((action = 'staff_membership.confirmed' AND created_at BETWEEN now() - interval '168 hours' AND now())
      OR (:'mode' = 'later' AND action = 'staff_membership.cutover'
          AND detail = jsonb_build_object('clientId', :'client'::uuid, 'tenantId', :'tenant'::uuid)))
    AND :'client'::uuid <> '00000000-0000-0000-0000-000000000000'::uuid
    AND :'tenant'::uuid <> '00000000-0000-0000-0000-000000000000'::uuid
    AND lower(detail->>'clientId') = :'client'::uuid::text AND lower(detail->>'tenantId') = :'tenant'::uuid::text
);
COMMIT;
SQL
)" || proof=""
  case "$proof" in
    t) return 0 ;;
    f) warn "Staff membership could not be confirmed. The installed version is still running. If you changed the MSP app, follow docs/APP-MSP.md and run compose up -d --no-deps web api first. Add acct to MSP access tokens. Sign out and sign in as a Partner.Admin member. Check Settings > App registrations and retry within seven days." ;;
    *) warn "The installed version is still running. Could not read the staff check. Confirm the MSP switch or wait for automatic return. Check database access and the encrypted MSP app."
       if [ "$1" = later ]; then
         warn "If the first preparation left a damaged msp-app.pending.json and no msp-app.json, verify the original app and secret. Over SSH, use client-secrets.sh clear-app AZURE_AD_CLIENT_SECRET with --reason, then sign in again as a Partner.Admin member. See docs/INSTALL.md."
       fi ;;
  esac
  return 1
}
