"""Runs restore.sh against a real, disposable PostgreSQL. Only Docker is replaced: its commands run on this computer.

The power cuts stop the script between two commands. They do not test what a disk loses or how Docker restarts containers."""
import base64
import concurrent.futures
import os
import pathlib
import shutil
import shlex
import signal
import subprocess
import tempfile
import time
import unittest

DEPLOY = pathlib.Path(__file__).resolve().parent.parent
BIN = max(pathlib.Path("/usr/lib/postgresql").glob("*/bin"), key=lambda path: int(path.parent.name))
SERVICES = {"postgres", "api", "web", "caddy"}
CLIENT = "00000000-0000-0000-0000-000000000001"
TENANT = "00000000-0000-0000-0000-000000000002"
BINDING = CLIENT + "/" + TENANT

# Counts every command that changes something and cuts the power before number $CUT.
COUNT = '''#!/bin/bash
count=$(( $(cat "$T/count") + 1 )); echo $count > "$T/count"
if [ "$count" = "${CUT:-}" ]; then kill -9 0; fi
'''
DOCKER = COUNT + r'''
all="$*"; echo "$all" >> "$T/calls"
while [ $# -gt 0 ]; do case "$1" in exec|run|stop|up|version|info|image) break ;; *) shift ;; esac; done
action="${1:-}"; [ $# -eq 0 ] || shift
fail() { [ "${FAIL:-}" = "$1" ] && { echo "injected $1" >&2; exit 1; }; return 0; }
case "$action $*" in
  "exec -T postgres df"*) echo "x 1 1 ${FREE:-99999999} 1% /" ;;
  "exec -T postgres pg_dump"*) fail copy; shift 2; exec "$@" ;;
  "exec -T postgres pg_restore -U"*) shift 2; fail restore; exec "$@" ;;
  "exec -T postgres psql"*) shift 2
    text=$(cat); case "$text" in *"count(*) FROM pg_database WHERE datname = "*) fail lookup ;; esac
    printf '%s\n' "$text" | "$@" ;;
  "exec -T postgres"*) shift 2; exec "$@" ;;
  "exec -T caddy"*) grep -qx caddy "$T/running" ;;
  "run "*" -e STYRIMP_STAGED_RESTORE=1 migrate --migrate --stage-restore")
    [ "$POSTGRES_DB" = styrimp_restore_new ] || exit 1
    psql -qX -v ON_ERROR_STOP=1 -U styrimp -d "$POSTGRES_DB" -v binding="${STAGED_BINDING:-$BINDING}" <<'SQL' || exit 1
BEGIN;
SELECT set_config('styrimp.restored_msp', :'binding', true);
DO $restore$ BEGIN
  EXECUTE format('ALTER DATABASE %I SET styrimp.restored_msp = %L', current_database(),
      current_setting('styrimp.restored_msp'));
END $restore$;
COMMIT;
SQL
    echo "migration details $TEST_SECRET"; [ -z "${DELAY:-}" ] || { /usr/bin/sleep "$DELAY"; echo "late details"; }; fail migrate; psql -qX -v ON_ERROR_STOP=1 -U styrimp -d "$POSTGRES_DB" -c "INSERT INTO \"__EFMigrationsHistory\" VALUES ('installed'); ALTER TABLE customers ADD IF NOT EXISTS access_hold boolean DEFAULT true; UPDATE customers SET access_hold = true" ;;
  "run "*"--entrypoint sh api "*) shift 6; case "$*" in *STORAGE*tar*) fail storage ;; *CLIENT_SECRETS*tar*) fail credentials ;; esac; exec sh "$@" ;;
  "run "*" api --client-secrets staff-binding") echo "${STAFF_BINDING-installation}" ;;
  "run "*" api --client-secrets check") for a in "$@"; do case "$a" in CLIENT_SECRETS_ROOT=*) export "$a" ;; esac; done
    ! grep -qs unreadable "$CLIENT_SECRETS_ROOT/client-secrets.json" "$CLIENT_SECRETS_ROOT/customer-app.json" "$CLIENT_SECRETS_ROOT/msp-app.json" ;;
  "run "*"--entrypoint sh web "*) shift 6; fail web; exec sh "$@" ;;
  "run "*"--entrypoint sh caddy "*) echo "probe details" >&2; fail ready; grep -qx api "$T/running" ;;
  "stop "*) for s in "$@"; do sed -i "/^$s\$/d" "$T/running"; done ;;
  "up --no-deps --force-recreate --exit-code-from migrate migrate")
    fail update ;;
  "up -d --no-deps api web caddy") printf '%s\n' postgres api web caddy > "$T/running" ;;
  "up -d")
    if [ "$CHECK_RESTART" = 1 ]; then
      psql -XqAt -v ON_ERROR_STOP=1 -U styrimp -d styrimp -v binding="$BINDING" <<'SQL' | grep -qx t || exit 1
SELECT coalesce(current_setting('styrimp.restored_msp', true) = :'binding', false)
    AND EXISTS (SELECT FROM "__EFMigrationsHistory" WHERE id = 'installed');
SQL
    fi
    printf '%s\n' postgres api web caddy > "$T/running" ;;
  "up "*postgres) echo postgres >> "$T/running" ;;
  "up "*"api web") case "$all" in *update-trial.yml*) ;; *) echo "jobs would run"; exit 1 ;; esac; printf '%s\n' api web >> "$T/running" ;;
esac
'''


class Site:
    """One installation with old data, next to a complete backup of the new data."""

    def __init__(self, folder):
        self.t = pathlib.Path(folder)
        self.pg = self.t / "pg"
        subprocess.run([BIN / "initdb", "-D", self.pg, "-U", "styrimp", "-A", "trust", "--no-sync"], check=True, stdout=subprocess.DEVNULL)
        subprocess.run([BIN / "pg_ctl", "-D", self.pg, "-w", "-l", self.t / "pg.log", "-o",
                        f"-c listen_addresses='' -k {self.t} -c fsync=off", "start"], check=True, stdout=subprocess.DEVNULL)
        tools = self.t / "bin"
        tools.mkdir()
        scripts = {"docker": DOCKER, "id": "#!/bin/bash\necho 0\n", "sleep": "#!/bin/bash\n"}
        for name in ("mv", "rm", "rmdir", "mkdir", "sync"):
            scripts[name] = COUNT + f'exec /usr/bin/{name} "$@"\n'
        for name, script in scripts.items():
            (tools / name).write_text(script)
            (tools / name).chmod(0o700)
        self.root = self.t / "styrimp"
        self.journal = self.root / ".updater/restore-journal"
        self.journal.parent.mkdir(parents=True, mode=0o700)
        shutil.copytree(DEPLOY, self.root / "releases/1.0.0/deploy", ignore=shutil.ignore_patterns("tests", "__pycache__"))
        (self.root / "current").symlink_to("releases/1.0.0")
        key = base64.b64encode(bytes(32)).decode()
        (self.root / "styrimp.env").write_text(f"POSTGRES_DB='styrimp'\nPOSTGRES_USER='styrimp'\nCLIENT_SECRETS_ENCRYPTION_KEY='{key}'\n")
        self.environment = dict(os.environ, PATH=f"{tools}:{BIN}:/usr/bin:/bin", T=str(self.t), PGHOST=str(self.t), STYRIMP_INSTALL_ROOT=str(self.root), BINDING=BINDING,
                                ACCESS_RECORD_ROOT=str(self.t / "record"), STORAGE_ROOT=str(self.t / "storage"), CLIENT_SECRETS_ROOT=str(self.t / "secrets"))
        self.reset("new")
        self.sets = self.t / "set"
        self.sets.mkdir()
        self.dump, self.storage, self.secrets = (self.sets / f"styrimp-{name}" for name in
                                                 ("db-20260101-030000.dump", "storage-20260101-030000.tar.gz", "client-secrets-20260101-030000.tar.gz"))
        self.checksums = self.sets / "styrimp-checksums-20260101-030000.sha256"
        subprocess.run([BIN / "pg_dump", "-U", "styrimp", "-Fc", "-f", self.dump, "styrimp"], check=True, env=self.environment)
        for folder, archive in (("storage", self.storage), ("secrets", self.secrets)):
            subprocess.run(["tar", "--exclude=./client-secrets.lock", "-czf", archive, "-C", self.t / folder, "."], check=True)
        self.note_checksums()

    def note_checksums(self):
        files = [path.name for path in (self.dump, self.storage, self.secrets)]
        self.checksums.write_bytes(subprocess.run(["sha256sum", *files], cwd=self.sets, check=True, capture_output=True).stdout)

    def copies(self):
        return sorted((self.root / "backups").glob("before-restore-*"))

    def sql(self, database, text):
        return subprocess.run([BIN / "psql", "-qXtA", "-v", "ON_ERROR_STOP=1", "-U", "styrimp", "-d", database], input=text, check=True,
                              capture_output=True, text=True, env=self.environment).stdout.split()

    def reset(self, name="old"):
        for database in ("styrimp", "styrimp_restore_new", "styrimp_restore_old"):
            self.sql("postgres", f"DROP DATABASE IF EXISTS {database} WITH (FORCE)")
        self.sql("postgres", "CREATE DATABASE styrimp")
        self.sql("styrimp", f"""CREATE TABLE "__EFMigrationsHistory" (id text); INSERT INTO "__EFMigrationsHistory" VALUES ('first');
            CREATE TABLE customers (name text); INSERT INTO customers VALUES ('{name}');
            CREATE TABLE filler AS SELECT md5(n::text) AS value FROM generate_series(1, 3000) n;""")
        for folder in ("storage", "secrets"):
            path = self.t / folder
            shutil.rmtree(path, ignore_errors=True)
            (path / "sub").mkdir(parents=True)
            (path / "same").write_text(name)
            (path / name).write_text(name)
            (path / "sub/.hidden").write_text(name)
        (self.t / "secrets/customer-app.json").write_text(name)
        (self.t / "secrets/msp-app.json").write_text(name)
        (self.t / "secrets/client-secrets.lock").touch()
        self.journal.unlink(missing_ok=True)
        shutil.rmtree(self.root / "backups", ignore_errors=True)
        (self.root / "backups").mkdir()
        (self.t / "calls").write_text("")
        (self.t / "running").write_text("\n".join(SERVICES) + "\n")
        (self.t / "count").write_text("0")

    def run(self, *args, **extra):
        return subprocess.run(["bash", str(self.root / "current/deploy/restore.sh"), *map(str, args)], capture_output=True, text=True,
                              timeout=60, env={**self.environment, **extra}, start_new_session=True)

    def restore(self, **extra):
        return self.run(self.dump, self.storage, "--client-secrets", self.secrets, "--yes", **extra)

    def state(self):
        """'old' or 'new' when every part belongs to the same data and nothing is left over. Anything else describes the problem."""
        names = self.sql("postgres", "SELECT datname FROM pg_database WHERE datname LIKE 'styrimp%' ORDER BY 1")
        running = set((self.t / "running").read_text().split())
        if names != ["styrimp"] or running != SERVICES or self.journal.exists():
            return f"databases {names}, running {running}, journal {self.journal.exists()}"
        name, = self.sql("styrimp", "SELECT name FROM customers")
        if self.sql("styrimp", "SELECT count(*) FROM filler") != ["3000"]:
            return "rows are missing"
        for folder in ("storage", "secrets"):
            path = self.t / folder
            files = {str(p.relative_to(path)): p.read_text() for p in path.rglob("*") if p.is_file() and p.name != "client-secrets.lock"}
            expected = {"same": name, name: name, "sub/.hidden": name}
            if folder == "secrets":
                expected["customer-app.json"] = name
                expected["msp-app.json"] = name
            if files != expected:
                return f"{folder} {files}, database {name}"
            if len(list(path.iterdir())) != (6 if folder == "secrets" else 3):
                return f"{folder} has leftovers"
        return name

    def close(self):
        subprocess.run([BIN / "pg_ctl", "-D", self.pg, "-m", "immediate", "stop"], check=True, stdout=subprocess.DEVNULL)


class RestoreTests(unittest.TestCase):
    def setUp(self):
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.site = Site(folder.name)
        self.addCleanup(self.site.close)
        self.site.reset()

    def assert_old(self, result, text):
        self.assertNotEqual(result.returncode, 0)
        self.assertIn(text, result.stdout + result.stderr)
        self.assertEqual(self.site.state(), "old", result.stderr)

    def test_everything_is_replaced_and_brought_to_the_installed_version(self):
        site = self.site
        inode = (site.t / "secrets/client-secrets.lock").stat().st_ino
        result = site.restore()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(site.state(), "new")
        self.assertEqual(site.sql("styrimp", 'SELECT id FROM "__EFMigrationsHistory"'), ["first", "installed"])
        self.assertEqual((site.t / "secrets/client-secrets.lock").stat().st_ino, inode)
        calls = (site.t / "calls").read_text()
        self.assertIn("msp-app.json", calls)
        self.assertIn("STYRIMP_RESTORE_CREDENTIALS=1", calls)
        self.assertEqual([(site.t / "secrets" / name).stat().st_mode & 0o7777 for name in (".", "new", "sub")], [0o2750, 0o640, 0o2750])

    def test_restore_and_undo_restart_the_matching_msp_generation_before_sign_in(self):
        site = self.site
        original = BINDING + "/00000000-0000-0000-0000-000000000003"
        staged = BINDING + "/00000000-0000-0000-0000-000000000004"
        site.sql("postgres", f"ALTER DATABASE styrimp SET styrimp.restored_msp = '{original}'")
        site.sql("styrimp", """INSERT INTO "__EFMigrationsHistory" VALUES ('installed')""")
        self.assert_old(site.restore(FAIL="web", BINDING=original, STAGED_BINDING=staged, CHECK_RESTART="1"),
                        "The previous data is unchanged and in use")
        self.assertEqual(site.sql("styrimp", "SHOW styrimp.restored_msp"), [original])
        self.assertIn("up -d\n", (site.t / "calls").read_text())
        result = site.restore(BINDING=staged, CHECK_RESTART="1")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(site.sql("styrimp", "SHOW styrimp.restored_msp"), [staged])
        self.assertEqual(site.state(), "new")

    def test_rollback_preserves_only_the_active_replacement_restart_allowance(self):
        site = self.site
        env = site.root / "styrimp.env"
        env.write_text(env.read_text() + f"AZURE_AD_CLIENT_ID='{CLIENT}'\nAZURE_AD_TENANT_ID='{TENANT}'\n")
        (site.root / "current/deploy/check-staff").write_text("later")
        client = "00000000-0000-0000-0000-000000000003"
        generation = "00000000-0000-0000-0000-000000000004"
        binding = f"{client}/{TENANT}/{generation}"
        for active in (generation, CLIENT):
            site.sql("postgres", f"ALTER DATABASE styrimp SET styrimp.restored_msp = '{binding}'")
            result = site.run(site.dump, "--yes", STYRIMP_IN_TRANSACTION="1", STAFF_BINDING=f"{client}/{active}")
            self.assertEqual(result.returncode, 0, result.stderr)
            self.assertEqual(site.sql("styrimp", "SELECT current_setting('styrimp.restored_msp', true) IS NULL"),
                             ["f" if active == generation else "t"])

    def test_pre_cutover_database_restores_without_proving_staff_for_the_next_update(self):
        site = self.site
        root = site.root
        env = root / "styrimp.env"
        env.write_text(env.read_text() + f"""STYRIMP_VERSION='0.4.20'
AZURE_AD_CLIENT_ID='{CLIENT}'
AZURE_AD_TENANT_ID='{TENANT}'
PARTNER_CENTER_TENANT_ID='{TENANT}'
""")
        # A legacy database with both April baseline IDs and no staff confirmation.
        site.sql("styrimp", """TRUNCATE "__EFMigrationsHistory";
            INSERT INTO "__EFMigrationsHistory" VALUES ('20260414214951_AddBaselineTables'), ('20260416064336_AddBaselineTables');
            CREATE TABLE audit_events(action text, result text, detail jsonb, created_at timestamptz, target_id uuid);""")
        subprocess.run([BIN / "pg_dump", "-U", "styrimp", "-Fc", "-f", site.dump, "styrimp"], check=True, env=site.environment)
        site.note_checksums()
        site.reset()
        result = site.run(site.dump, "--yes")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("acct", result.stderr)
        self.assertEqual(site.sql("styrimp", 'SELECT id FROM "__EFMigrationsHistory" ORDER BY id'),
                         ["20260414214951_AddBaselineTables", "20260416064336_AddBaselineTables", "installed"])
        self.assertEqual(site.sql("styrimp", "SHOW styrimp.restored_msp"), [BINDING])
        self.assertEqual(site.sql("styrimp", "SELECT count(*) FROM audit_events"), ["0"])
        self.assertEqual((site.t / "calls").read_text().count("STYRIMP_STAGED_RESTORE=1"), 1)

        # Exercise the actual backup command and restore it into an existing database, as restore.sh does.
        subprocess.run(["bash", "-ec", '. "$1"; write_backup_set "$2" 20260101-040000', "test",
                        root / "current/deploy/lib.sh", root / "backups"], env=site.environment, check=True, capture_output=True)
        dump = root / "backups/styrimp-db-20260101-040000.dump"
        # A custom dump retains database properties for --create. Never use it to replay a backup.
        create_sql = subprocess.check_output([BIN / "pg_restore", "--create", "--file=-", dump], env=site.environment)
        self.assertIn(b"styrimp.restored_msp", create_sql)
        site.sql("postgres", "CREATE DATABASE replay")
        subprocess.run([BIN / "pg_restore", "-U", "styrimp", "-d", "replay", "--no-owner", "--no-privileges",
                        "--exit-on-error", dump], env=site.environment, check=True)
        self.assertEqual(site.sql("replay", "SELECT current_setting('styrimp.restored_msp', true) IS NULL"), ["t"])

        release = site.t / "release"
        shutil.copytree(root / "current/deploy", release / "deploy")
        (release / "VERSION").write_text("0.4.21")
        (site.t / "calls").write_text("")
        result = subprocess.run(["bash", release / "deploy/update.sh"], env=site.environment, capture_output=True, text=True)
        self.assertEqual(result.returncode, 42, result.stderr)
        self.assertIn("Partner.Admin", result.stderr)
        self.assertNotRegex((site.t / "calls").read_text(), "stop -t|pg_dump|--exit-code-from|build --pull")

        # A fresh sign-in makes an update eligible. Fail the trial after the real backup,
        # then exercise the updater's own rollback, including its second pg_restore.
        (root / "backups").chmod(0o700)
        install = site.t / "bin/install"
        install.write_text("""#!/bin/bash
[[ ${!#} == "$STYRIMP_INSTALL_ROOT/"* ]] || exit 1
if [[ "$*" == *"-g 1654"* ]]; then mkdir -p "${!#}"; exit; fi
exec /usr/bin/install "$@"
""")
        install.chmod(0o700)
        site.sql("styrimp", """INSERT INTO audit_events SELECT 'staff_membership.confirmed', 'success',
            jsonb_build_object('clientId', split_part(current_setting('styrimp.restored_msp'), '/', 1),
                               'tenantId', split_part(current_setting('styrimp.restored_msp'), '/', 2)), now()""")
        result = subprocess.run(["bash", release / "deploy/update.sh"], env=dict(site.environment, FAIL="update"),
                                capture_output=True, text=True, timeout=60)
        self.assertIn("failed during migrate", result.stderr)
        self.assertTrue((root / ".updater/operation/restored").exists())
        self.assertIn("pg_restore -U", (site.t / "calls").read_text())
        self.assertNotIn("--stage-restore", (site.t / "calls").read_text())
        self.assertEqual(site.sql("styrimp", "SHOW styrimp.restored_msp"), [BINDING])
        site.sql("styrimp", "UPDATE audit_events SET created_at = now() - interval '9 days'")
        (site.t / "running").write_text("postgres\n")
        subprocess.run(["bash", "-ec", '. "$1"; compose up -d', "test", root / "current/deploy/lib.sh"],
                       env=dict(site.environment, CHECK_RESTART="1"), check=True, capture_output=True)
        self.assertEqual(site.state(), "old")
        self.assertEqual(site.sql("styrimp", "SELECT action FROM audit_events"), ["staff_membership.confirmed"])
        result = subprocess.run(["bash", release / "deploy/update.sh"], env=site.environment, capture_output=True, text=True)
        self.assertEqual(result.returncode, 42, result.stderr)

        # A changed configuration must never inherit the old allowance.
        env.write_text(env.read_text().replace(CLIENT, TENANT))
        result = site.run(dump, "--yes", STYRIMP_IN_TRANSACTION="1")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(site.sql("styrimp", "SELECT current_setting('styrimp.restored_msp', true) IS NULL"), ["t"])

    def test_private_output_is_redacted_and_shown_only_on_failure(self):
        key = base64.b64encode(bytes(32)).decode()
        for part in ("migrate", "ready", ""):
            with self.subTest(part=part):
                result = self.site.restore(FAIL=part, TEST_SECRET=key)
                log = self.site.journal.parent / "restore-private.log"
                self.assertEqual(log.stat().st_mode & 0o777, 0o600)
                self.assertNotIn(key, log.read_text() + result.stdout + result.stderr)
                self.assertIn("migration details [redacted]", log.read_text())
                self.assertEqual("probe details" in log.read_text(), part != "migrate")
                self.assertEqual(result.returncode, int(bool(part)))
                self.assertEqual(str(log) in result.stderr, bool(part))
                self.assertEqual("migration details" in result.stderr, bool(part))
                self.assertNotIn("details", result.stdout)

    def test_the_private_log_never_decides_the_result(self):
        settings = self.site.root / "styrimp.env"
        settings.write_text(settings.read_text() + "POSTGRES_DB='styrimp' \nnot a setting\n")
        log = self.site.journal.parent / "restore-private.log"
        for blocked in (False, True):
            if blocked:
                (log.parent / (log.name + ".new")).mkdir()
            for part in ("", "migrate"):
                with self.subTest(blocked=blocked, part=part):
                    log.unlink(missing_ok=True)
                    result = self.site.restore(FAIL=part, DELAY="1", TEST_SECRET="x")
                    self.assertEqual(result.returncode, int(bool(part)), result.stderr)
                    self.assertNotIn("Traceback", result.stderr)
                    self.assertEqual("Could not keep the private output" in result.stderr, blocked)
                    self.assertEqual(log.exists() and "late details" in log.read_text(), not blocked)

    def test_an_interruption_during_a_private_step_keeps_the_previous_data(self):
        site = self.site
        for number in (signal.SIGINT, signal.SIGHUP):
            with self.subTest(number=number):
                site.reset()
                process = subprocess.Popen(["bash", site.root / "current/deploy/restore.sh", site.dump, site.storage, "--client-secrets", site.secrets, "--yes"],
                                           env=dict(site.environment, DELAY="5", TEST_SECRET="x"), stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, start_new_session=True,
                                           # A shell job started with & ignores SIGINT and passes that on.
                                           preexec_fn=lambda: [signal.signal(n, signal.SIG_DFL) for n in (signal.SIGINT, signal.SIGHUP)])
                for line in process.stdout:
                    if "Bringing the copy" in line: break
                time.sleep(1)
                os.killpg(process.pid, number)
                _, error = process.communicate(timeout=60)
                self.assertNotEqual(process.returncode, 0, error)
                self.assertNotIn("Traceback", error)
                self.assertEqual(site.state(), "old", error)

    def test_encoded_secrets_and_endless_lines_stay_out_of_the_private_log(self):
        settings = self.site.root / "styrimp.env"
        settings.write_text(settings.read_text() + "AZURE_AD_CLIENT_SECRET='S3cr+t/Value=='\n")
        lines = ["S3cr+t/Value==", "S3cr%2Bt%2FValue%3D%3D", "S3cr%2Bt/Value%3D%3D", "S3cr\\u002Bt/Value==", "a" * 200_000 + "S3cr+t/Value==", "last"]
        script = "import sys; sys.path.insert(0, sys.argv[1]); import installer; installer.restore_output(True)"
        subprocess.run(["/usr/bin/python3", "-I", "-B", "-c", script, self.site.root / "current/deploy"], env=self.site.environment,
                       input="\n".join(lines), text=True, check=True)
        log = (self.site.journal.parent / "restore-private.log").read_text()
        self.assertEqual(log.splitlines()[1:], ["[redacted]"] * 4 + ["[line too long]", "last"])

    def test_only_the_named_parts_are_replaced(self):
        site = self.site
        result = site.run(site.dump, "--yes")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(site.sql("styrimp", "SELECT name FROM customers"), ["new"])
        self.assertTrue((site.t / "storage/old").exists() and (site.t / "secrets/old").exists())

    def test_a_missing_database_can_be_restored(self):
        site = self.site
        site.sql("postgres", "DROP DATABASE styrimp")
        # A failure never leaves the restored database next to the old files.
        self.assertIn("Nothing was changed", site.restore(FAIL="lookup").stderr)
        self.assertFalse(site.journal.exists())
        for part in ("storage", "ready"):
            result = site.restore(FAIL=part)
            self.assertNotEqual(result.returncode, 0)
            self.assertIn("There was no database before this restore", result.stderr)
            self.assertEqual(site.sql("postgres", "SELECT datname FROM pg_database WHERE datname LIKE 'styrimp%'"), [])
            self.assertEqual(((site.t / "storage/same").read_text(), (site.t / "secrets/same").read_text()), ("old", "old"))
        self.assertNotIn("api", (site.t / "running").read_text())
        site.checksums.unlink()
        result = site.restore()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(site.state(), "new")
        # What survived is copied although the database is gone.
        copy, = site.copies()
        self.assertEqual(sorted(path.name.split("-2")[0] for path in copy.iterdir()), ["styrimp-checksums", "styrimp-client-secrets", "styrimp-storage"])

    def test_an_earlier_copy_is_never_reused_or_removed(self):
        site = self.site
        site.checksums.unlink()
        (site.t / "bin/date").write_text("#!/bin/bash\necho 20260101-000000\n")
        (site.t / "bin/date").chmod(0o700)
        earlier = site.root / "backups/before-restore-20260101-000000"
        earlier.mkdir()
        (earlier / "kept").touch()
        self.assert_old(site.restore(FAIL="copy"), "could not be created. Nothing was changed")
        self.assertTrue((earlier / "kept").exists())

    def test_damaged_archives_change_nothing_and_never_stop_the_service(self):
        site = self.site
        for path in (site.dump, site.storage, site.secrets):
            good = path.read_bytes()
            middle = len(good) // 2
            for name, data in {"empty": b"", "cut": good[:middle], "last bytes": good[:-20], "text": b"backup\n" * 50}.items():
                with self.subTest(file=path.name, damage=name):
                    path.write_bytes(data)
                    result = site.restore(FAIL="")
                    self.assert_old(result, "damaged or incomplete. Nothing was changed")
                    self.assertNotIn("Restoring a copy", result.stdout)
                    # Archives of earlier releases have no checksums, but these kinds of damage are still found.
                    site.checksums.rename(site.t / "aside")
                    self.assert_old(site.restore(FAIL=""), "damaged or incomplete. Nothing was changed")
                    (site.t / "aside").rename(site.checksums)
            path.write_bytes(good)
        self.assertEqual(site.restore().returncode, 0)
        self.assertEqual(site.state(), "new")

    def test_one_changed_byte_is_refused(self):
        site = self.site
        for path in (site.dump, site.storage, site.secrets):
            good = path.read_bytes()
            for part in range(1, 12):
                with self.subTest(file=path.name, part=part):
                    position = len(good) * part // 12
                    path.write_bytes(good[:position] + bytes([good[position] ^ 3]) + good[position + 1:])
                    self.assert_old(site.restore(), "damaged or incomplete. Nothing was changed")
            path.write_bytes(good)
        site.checksums.write_text("")
        self.assert_old(site.restore(), "The checksum file")

    def test_a_backup_without_checksums_keeps_a_usable_copy_of_the_current_data(self):
        site = self.site
        self.assertEqual(site.restore().returncode, 0)
        self.assertEqual(site.copies(), [])
        site.reset()
        site.checksums.unlink()
        # A changed default is valid for pg_restore. Only the copy helps against it.
        site.sql("styrimp", "ALTER TABLE customers ADD status text DEFAULT 'active'")
        good = site.t / "good.dump"
        subprocess.run([BIN / "pg_dump", "-U", "styrimp", "-Fc", "-f", good, "styrimp"], check=True, env=site.environment)
        self.assertEqual(good.read_bytes().count(b"'active'"), 1)
        damaged = site.sets / "old.dump"
        damaged.write_bytes(good.read_bytes().replace(b"'active'", b"'abtive'"))
        result = site.run(damaged, site.storage, "--client-secrets", site.secrets, "--yes")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIn("damage may stay unnoticed", result.stderr)
        default = "SELECT column_default FROM information_schema.columns WHERE table_name = 'customers' AND column_name = 'status'"
        self.assertEqual(site.sql("styrimp", default), ["'abtive'::text"])
        copy, = site.copies()
        self.assertIn(str(copy), result.stdout)
        self.assertEqual([path.stat().st_mode & 0o077 for path in (copy, *copy.iterdir())], [0] * 5)
        stamp = copy.name.removeprefix("before-restore-")
        back = site.run(copy / f"styrimp-db-{stamp}.dump", copy / f"styrimp-storage-{stamp}.tar.gz",
                        "--client-secrets", copy / f"styrimp-client-secrets-{stamp}.tar.gz", "--yes")
        self.assertEqual(back.returncode, 0, back.stderr)
        self.assertEqual(site.state(), "old")
        self.assertEqual(site.sql("styrimp", default), ["'active'::text"])
        self.assertEqual(len(site.copies()), 1)

    def test_current_data_that_cannot_be_copied_needs_a_decision(self):
        site = self.site
        site.checksums.unlink()
        self.assert_old(site.restore(FAIL="copy"), "add --without-copy")
        self.assertEqual(site.copies(), [])
        result = site.run(site.dump, site.storage, "--client-secrets", site.secrets, "--yes", "--without-copy", FAIL="copy")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(site.state(), "new")

    def test_credentials_the_key_cannot_read_are_refused(self):
        site = self.site
        with tempfile.TemporaryDirectory() as folder:
            (pathlib.Path(folder) / "client-secrets.json").write_text("unreadable")
            subprocess.run(["tar", "-czf", site.secrets, "-C", folder, "."], check=True)
        site.note_checksums()
        self.assert_old(site.restore(), "cannot be read with the key in")

    def test_older_archive_removes_customer_app_and_before_copy_preserves_it(self):
        site = self.site
        with tempfile.TemporaryDirectory() as folder:
            (pathlib.Path(folder) / "client-secrets.json").write_text("legacy")
            subprocess.run(["tar", "-czf", site.secrets, "-C", folder, "."], check=True)
        # Legacy sets without checksums cause restore.sh to take a fresh backup first.
        site.checksums.unlink()
        result = site.restore()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertFalse((site.t / "secrets/customer-app.json").exists())
        self.assertFalse((site.t / "secrets/msp-app.json").exists())
        archive, = site.copies()[0].glob("*-client-secrets-*.tar.gz")
        for file in ("./customer-app.json", "./msp-app.json"):
            self.assertEqual(subprocess.check_output(["tar", "-xOzf", archive, file]), b"old")

    def test_unreadable_msp_app_is_refused_before_switch(self):
        site = self.site
        with tempfile.TemporaryDirectory() as folder:
            (pathlib.Path(folder) / "msp-app.json").write_text("unreadable")
            subprocess.run(["tar", "-czf", site.secrets, "-C", folder, "."], check=True)
        site.note_checksums()
        self.assert_old(site.restore(), "cannot be read with the key in")
        self.assertNotIn(" stop ", (site.t / "calls").read_text())

    def test_unreadable_customer_app_is_refused_before_switch(self):
        site = self.site
        with tempfile.TemporaryDirectory() as folder:
            (pathlib.Path(folder) / "customer-app.json").write_text("unreadable")
            subprocess.run(["tar", "-czf", site.secrets, "-C", folder, "."], check=True)
        site.note_checksums()
        self.assert_old(site.restore(), "cannot be read with the key in")
        calls = (site.t / "calls").read_text()
        self.assertIn("api --client-secrets check", calls)
        self.assertNotIn(" stop ", calls)

    def test_unknown_data_under_the_reserved_names_is_never_touched(self):
        site = self.site
        for database in ("styrimp_restore_old", "styrimp_restore_new"):
            with self.subTest(database=database):
                site.sql("postgres", f"CREATE DATABASE {database}")
                site.sql(database, "CREATE TABLE unrelated (id int)")
                result = site.restore(FAIL="restore")
                self.assertIn("Data of another restore is still present", result.stderr)
                self.assertEqual(site.sql(database, "SELECT count(*) FROM unrelated"), ["0"])
                site.sql("postgres", f"DROP DATABASE {database}")
                self.assertEqual(site.state(), "old")
        for name in (".restore-moved", ".restore-old", ".restore-new"):
            for folder in ("storage", "secrets"):
                with self.subTest(name=name, folder=folder):
                    path = site.t / folder / name
                    path.mkdir()
                    self.assertIn("Data of another restore is still present", site.restore(FAIL="storage").stderr)
                    path.rmdir()
                    self.assertEqual(site.state(), "old")

    def test_a_failure_before_the_swap_removes_only_the_copies(self):
        # Even if such names appear afterwards, staging never renames or deletes current data.
        site = self.site
        site.sql("postgres", "CREATE DATABASE styrimp_restore_old")
        (site.t / "storage/.restore-moved").touch()
        site.journal.write_text("stage database storage credentials\n")
        self.assertEqual(site.run("--recover").returncode, 0)
        (site.t / "storage/.restore-moved").unlink()
        site.sql("postgres", "DROP DATABASE styrimp_restore_old")
        self.assertEqual(site.state(), "old")

    def test_the_check_runs_without_jobs_and_normal_services_follow(self):
        result = self.site.restore()
        self.assertEqual(result.returncode, 0)
        self.assertIn("access.sh status", result.stdout)
        self.assertEqual(self.site.sql("styrimp", "SELECT access_hold FROM customers"), ["t"])
        calls = (self.site.t / "calls").read_text()
        self.assertIn("acct", result.stderr)
        self.assertEqual(1, calls.count("STYRIMP_STAGED_RESTORE=1"))
        self.assertLess(calls.index("-e STYRIMP_STAGED_RESTORE=1 migrate --migrate --stage-restore"), calls.index(" stop "))
        ups = [shlex.split(line) for line in (self.site.t / "calls").read_text().splitlines() if " up " in line and "postgres" not in line]
        self.assertEqual([("api" in up, any(part.endswith("update-trial.yml") for part in up)) for up in ups], [(True, True), (False, False)])

    def test_another_database_is_refused(self):
        site = self.site
        site.sql("postgres", "CREATE DATABASE other")
        subprocess.run([BIN / "pg_dump", "-U", "styrimp", "-Fc", "-f", site.dump, "other"], check=True, env=site.environment)
        site.note_checksums()
        self.assert_old(site.restore(), "This is not a STYRIMP database backup")

    def test_too_little_space_is_noticed_first(self):
        self.assert_old(self.site.restore(FREE="1000"), "Nothing was changed")

    def test_a_failure_in_each_part_brings_the_previous_data_back(self):
        for part in ("restore", "migrate", "storage", "credentials", "ready", "web"):
            with self.subTest(part=part):
                self.site.reset()
                self.assert_old(self.site.restore(FAIL=part), "The previous data is unchanged and in use")

    def test_an_interrupted_restore_blocks_other_work_until_it_is_recovered(self):
        site = self.site
        site.journal.write_text("stage database storage credentials\n")
        for script in ("restore.sh", "backup.sh", "update.sh"):
            args = [str(site.dump), "--yes"] if script == "restore.sh" else []
            result = subprocess.run(["bash", str(site.root / "current/deploy" / script), *args], env=site.environment, capture_output=True, text=True)
            self.assertNotEqual(result.returncode, 0)
            self.assertIn("--recover", result.stderr)
        self.assertEqual(site.run("--recover").returncode, 0)
        self.assertEqual(site.state(), "old")
        self.assertIn("no interrupted restore", site.run("--recover").stderr)

    def test_rollback_of_an_update_replaces_only_the_database_and_starts_nothing(self):
        site = self.site
        result = site.run(site.dump, "--yes", STYRIMP_IN_TRANSACTION="1")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(site.sql("styrimp", "SELECT name FROM customers"), ["new"])
        self.assertEqual(site.sql("styrimp", 'SELECT id FROM "__EFMigrationsHistory"'), ["first"])
        self.assertNotIn("--stage-restore", (site.t / "calls").read_text())
        self.assertNotIn("api", (site.t / "running").read_text())
        self.assertTrue((site.t / "storage/old").exists())
        self.assertFalse(site.journal.exists())


class PowerCutTests(unittest.TestCase):
    def sweep(self, share, shares, transaction):
        with tempfile.TemporaryDirectory() as folder:
            site = Site(folder)
            try:
                extra = {"STYRIMP_IN_TRANSACTION": "1"} if transaction else {}
                run = (lambda **more: site.run(site.dump, "--yes", **extra, **more)) if transaction else site.restore
                site.reset()
                run()
                total, seen = int((site.t / "count").read_text()), set()
                for cut in range(1 + share, total + 1, shares):
                    site.reset()
                    result = run(CUT=str(cut))
                    assert result.returncode == -9, (cut, result.returncode, result.stderr)
                    if transaction:
                        # The updater repeats this step until it succeeds.
                        again = run()
                        assert again.returncode == 0 and site.sql("styrimp", "SELECT name FROM customers") == ["new"], (cut, again.stderr)
                        seen.add("new")
                        continue
                    if site.journal.exists():
                        # A second cut while going back must not hurt either.
                        (site.t / "count").write_text("0")
                        site.run("--recover", CUT=str(3 + cut % 9))
                        if site.journal.exists():
                            back = site.run("--recover")
                            assert back.returncode == 0, (cut, back.stderr)
                    state = site.state()
                    assert state in ("old", "new"), (cut, state)
                    if state == "new":
                        assert site.sql("styrimp", "SELECT access_hold FROM customers") == ["t"]
                    seen.add(state)
                return total, seen
            finally:
                site.close()

    def test_a_power_cut_before_any_command_leaves_one_complete_state(self):
        for transaction in (False, True):
            with self.subTest(transaction=transaction), concurrent.futures.ThreadPoolExecutor(4) as pool:
                results = list(pool.map(lambda share: self.sweep(share, 4, transaction), range(4)))
                self.assertGreater(results[0][0], 10 if transaction else 30)
                self.assertEqual(set.union(*(seen for _, seen in results)), {"new"} if transaction else {"old", "new"})
                print(f"Power cut before each of {results[0][0]} commands{' of an update rollback' if transaction else ''}")


if __name__ == "__main__":
    unittest.main()
