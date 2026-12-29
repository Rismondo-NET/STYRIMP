"""Runs restore.sh against a real, disposable PostgreSQL. Only Docker is replaced: its commands run on this computer."""
import base64
import concurrent.futures
import os
import pathlib
import shutil
import subprocess
import tempfile
import unittest

DEPLOY = pathlib.Path(__file__).resolve().parent.parent
BIN = max(pathlib.Path("/usr/lib/postgresql").glob("*/bin"), key=lambda path: int(path.parent.name))
SERVICES = {"postgres", "api", "web", "caddy"}

# Counts every command that changes something and cuts the power before number $CUT.
COUNT = '''#!/bin/bash
count=$(( $(cat "$T/count") + 1 )); echo $count > "$T/count"
if [ "$count" = "${CUT:-}" ]; then kill -9 0; fi
'''
DOCKER = COUNT + r'''
while [ $# -gt 0 ]; do case "$1" in exec|run|stop|up|version|info|image) break ;; *) shift ;; esac; done
action="${1:-}"; [ $# -eq 0 ] || shift
fail() { [ "${FAIL:-}" = "$1" ] && { echo "injected $1" >&2; exit 1; }; return 0; }
case "$action $*" in
  "exec -T postgres df"*) echo "x 1 1 ${FREE:-99999999} 1% /" ;;
  "exec -T postgres pg_restore -U"*) shift 2; fail restore; exec "$@" ;;
  "exec -T postgres"*) shift 2; exec "$@" ;;
  "exec -T caddy"*) grep -qx caddy "$T/running" ;;
  "run "*" migrate") fail migrate; psql -qX -v ON_ERROR_STOP=1 -U styrimp -d "$POSTGRES_DB" -c "INSERT INTO \"__EFMigrationsHistory\" VALUES ('installed')" ;;
  "run "*"--entrypoint sh api "*) shift 6; case "$*" in *STORAGE*tar*) fail storage ;; *CLIENT_SECRETS*tar*) fail credentials ;; esac; exec sh "$@" ;;
  "run "*"--entrypoint sh caddy "*) fail ready; grep -qx api "$T/running" ;;
  "stop "*) for s in "$@"; do sed -i "/^$s\$/d" "$T/running"; done ;;
  "up -d") printf '%s\n' postgres api web caddy > "$T/running" ;;
  "up "*postgres) echo postgres >> "$T/running" ;;
  "up "*"api web") printf '%s\n' api web >> "$T/running" ;;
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
        for name in ("mv", "rm", "rmdir", "mkdir"):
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
        self.environment = dict(os.environ, PATH=f"{tools}:{BIN}:/usr/bin:/bin", T=str(self.t), PGHOST=str(self.t), STYRIMP_INSTALL_ROOT=str(self.root),
                                STORAGE_ROOT=str(self.t / "storage"), CLIENT_SECRETS_ROOT=str(self.t / "secrets"))
        self.reset("new")
        self.dump, self.storage, self.secrets = (self.t / name for name in ("db.dump", "storage.tar.gz", "secrets.tar.gz"))
        subprocess.run([BIN / "pg_dump", "-U", "styrimp", "-Fc", "-f", self.dump, "styrimp"], check=True, env=self.environment)
        for folder, archive in (("storage", self.storage), ("secrets", self.secrets)):
            subprocess.run(["tar", "--exclude=./client-secrets.lock", "-czf", archive, "-C", self.t / folder, "."], check=True)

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
        (self.t / "secrets/client-secrets.lock").touch()
        self.journal.unlink(missing_ok=True)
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
            if files != {"same": name, name: name, "sub/.hidden": name}:
                return f"{folder} {files}, database {name}"
            if len(list(path.iterdir())) != (4 if folder == "secrets" else 3):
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
        self.assertEqual([(site.t / "secrets" / name).stat().st_mode & 0o7777 for name in (".", "new", "sub")], [0o2750, 0o640, 0o2750])

    def test_only_the_named_parts_are_replaced(self):
        site = self.site
        result = site.run(site.dump, "--yes")
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(site.sql("styrimp", "SELECT name FROM customers"), ["new"])
        self.assertTrue((site.t / "storage/old").exists() and (site.t / "secrets/old").exists())

    def test_a_missing_database_can_be_restored(self):
        self.site.sql("postgres", "DROP DATABASE styrimp")
        result = self.site.restore()
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertEqual(self.site.state(), "new")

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
            path.write_bytes(good)
        self.assertEqual(site.restore().returncode, 0)

    def test_changed_bytes_never_reach_the_current_data(self):
        site = self.site
        good = site.dump.read_bytes()
        for part in range(1, 12):
            with self.subTest(part=part):
                site.reset()
                position = len(good) * part // 12
                site.dump.write_bytes(good[:position] + bytes(byte ^ 0xFF for byte in good[position:position + 8]) + good[position + 8:])
                result = site.restore()
                self.assertEqual(site.state(), "new" if result.returncode == 0 else "old", result.stderr)

    def test_another_database_is_refused(self):
        site = self.site
        site.sql("postgres", "CREATE DATABASE other")
        subprocess.run([BIN / "pg_dump", "-U", "styrimp", "-Fc", "-f", site.dump, "other"], check=True, env=site.environment)
        self.assert_old(site.restore(), "This is not a STYRIMP database backup")

    def test_too_little_space_is_noticed_first(self):
        self.assert_old(self.site.restore(FREE="1000"), "Nothing was changed")

    def test_a_failure_in_each_part_brings_the_previous_data_back(self):
        for part in ("restore", "migrate", "storage", "credentials", "ready"):
            with self.subTest(part=part):
                self.site.reset()
                self.assert_old(self.site.restore(FAIL=part), "The previous data is unchanged and in use")

    def test_an_interrupted_restore_blocks_other_work_until_it_is_recovered(self):
        site = self.site
        site.journal.write_text("stage\n")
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
