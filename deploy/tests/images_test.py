"""Offline image format, update journal and release selection, without Docker."""
import fcntl
import hashlib
import io
import json
from pathlib import Path
import re
import signal
import subprocess
import sys
from types import SimpleNamespace
import tarfile
import unittest
from unittest.mock import patch

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parent))
import updater_test as update
import images

VERSION = update.VERSION
DEPLOY = update.DEPLOY
TARGET = "linux/amd64"


class Release(unittest.TestCase):
    def test_pins(self):
        lock = images.LOCK
        bases = [line.split()[1] for path in DEPLOY.glob("*.Dockerfile")
                 for line in path.read_text().splitlines() if line.startswith("FROM ")]
        self.assertEqual(set(bases), {f"{k}@{v}" for k, v in lock["build"].items()})
        compose = (DEPLOY / "docker-compose.yml").read_text()
        tags = re.findall(r"^    image: (.+)", compose, re.M)
        self.assertCountEqual(tags, [*lock["runtime"], *[
            "${STYRIMP_VERSION:+styrimp-" + app + ":}${STYRIMP_VERSION:-skye-" + app + ":${SKYE_VERSION:-}}" for app in ("api", "api", "web")]])
        self.assertEqual(set(lock["platforms"]), {"linux/amd64", "linux/arm64"})
        for pins in lock["platforms"].values():
            self.assertEqual(pins.keys(), lock["runtime"].keys())
        for group in [lock["runtime"], lock["build"], *lock["platforms"].values()]:
            for value in group.values():
                self.assertRegex(value, "^sha256:[0-9a-f]{64}$")

    def test_candidate_and_latest_ignore_companion(self):
        stable, _ = update.release(b"source")
        companion = dict(stable, tag_name="images-v" + VERSION, prerelease=True, id=46)
        self.assertIsNone(update.u.candidate(dict(companion, prerelease=False)))
        companion["assets"] = [dict(a, name=a["name"].replace("styrimp-", "styrimp-images-"))
                               for a in stable["assets"]]
        self.assertIsNone(update.u.candidate(companion))
        github = update.u.GitHub("example/example", update.TOKEN)
        with patch.object(github, "metadata", side_effect=[[companion] * 100, [stable]]) as get:
            self.assertEqual(github.latest("0.1.0"), update.u.candidate(stable))
            self.assertEqual([c.args[0] for c in get.call_args_list],
                             [f"/releases?per_page=100&page={n}" for n in (1, 2)])


class Bundle(unittest.TestCase):
    def setUp(self):
        self.tx = update.Transaction()
        self.addCleanup(self.tx.doCleanups)
        self.tx.setUp()
        for key in ("UPDATE_GITHUB_TOKEN", "DOCKER_CONTEXT", "DOCKER_HOST"):
            self.tx.environment.pop(key, None)
        self.root = self.tx.root
        self.deploy = self.tx.source / "deploy"
        helper = self.deploy / "images.py"
        self.running = self.root / "images-running"
        helper.write_text(helper.read_text().replace('TEMP_ROOT = Path("/var/tmp")', f'TEMP_ROOT = Path({str(self.root)!r})')
                          .replace('Path("/run/styrimp-images.lock")', f'Path({str(self.running)!r})'))
        self.path = self.root / images.filename(VERSION, TARGET)
        self.checksum = Path(str(self.path) + ".sha256")
        lock = json.loads((self.deploy / "images.lock").read_text())
        tags = ["styrimp-api:" + VERSION, "styrimp-web:" + VERSION, *lock["runtime"]]
        self.configs = {tag: json.dumps(dict(os="linux", architecture="amd64", label=tag)) for tag in tags}
        for tag in lock["runtime"]:
            lock["platforms"][TARGET][tag] = "sha256:" + hashlib.sha256(self.configs[tag].encode()).hexdigest()
        (self.deploy / "images.lock").write_text(json.dumps(lock))
        self.state = self.root / "tags"
        self.state.write_text(json.dumps(self.configs))
        (self.tx.calls / "docker").rename(self.tx.calls / "compose-fixture")
        self.tx.command("docker", '''
case "$1" in
  save|load|version|image) ;;
  info) if [[ $# -gt 1 ]]; then echo "$SKYE_INSTALL_ROOT"; exit; fi ;&
  *) exec compose-fixture "$@" ;;
esac
echo "$*" >> "$SKYE_INSTALL_ROOT/calls"
exec python3 - "$@" <<'FAKE'
import io, json, os, sys, tarfile
from pathlib import Path
p = Path(os.environ["SKYE_INSTALL_ROOT"]) / "tags"
tags = json.loads(p.read_text())
cmd, *args = sys.argv[1:]
if cmd == "version":
    print("linux/amd64")
elif cmd == "save":
    with tarfile.open(args[1], "w") as archive:
        def add(name, data):
            item = tarfile.TarInfo(name)
            item.size = len(data)
            archive.addfile(item, io.BytesIO(data))
        rows = []
        add("layer", b"fixture")
        for i, tag in enumerate(args[2:]):
            config = f"blobs/sha256/{i}"
            add(config, tags[tag].encode())
            rows.append(dict(Config=config, Layers=["layer"], RepoTags=["docker.io/library/" + tag]))
        add("manifest.json", json.dumps(rows).encode())
elif cmd == "load":
    with tarfile.open(args[1]) as archive:
        for row in json.load(archive.extractfile("manifest.json")):
            config = archive.extractfile(row["Config"]).read().decode()
            if "WRONG_ID" in os.environ: config += " "
            tags[row["RepoTags"][0]] = config
            if "TERMINATE" in os.environ:
                p.write_text(json.dumps(tags))
                import signal
                os.kill(os.getppid(), int(os.environ["TERMINATE"]))
                sys.exit(1)
            if "LOAD_FAIL" in os.environ:
                p.write_text(json.dumps(tags))
                sys.exit(1)
elif args[0] == "inspect":
    if len(args) == 2:
        sys.exit(int(args[1] not in tags))
    for tag in args[-2:]:
        print(tags[tag])
elif args[0] == "tag":
    if args[2] == os.environ.get("FAIL_TAG"):
        sys.exit(1)
    tags[args[2]] = tags[args[1]]
elif args[0] == "rm":
    tags.pop(args[1], None)
elif args[0] == "ls" and "{{.Repository}}" in args[-1]:
    print(*tags, sep=chr(10))
elif args[0] == "ls" and "--no-trunc" in args and args[-1] in tags:
    print(args[-1])
p.write_text(json.dumps(tags))
FAKE
''')
        self.run_helper("create", "--version", VERSION, "--output", self.root)
        self.state.write_text("{}")
        self.tx.trace.write_text("")

    def run_helper(self, *args, ok=True, **extra):
        result = subprocess.run([sys.executable, "-I", self.deploy / "images.py", *args],
                                env={**self.tx.environment, **extra}, capture_output=True, text=True)
        self.assertEqual(result.returncode == 0, ok, result.stderr)
        self.assertNotIn("Traceback", result.stderr)
        return result.stderr

    def reject(self):
        self.run_helper("load", self.path, "--version", VERSION, ok=False)
        self.assertNotIn("load -i", self.tx.trace.read_text())
        self.assertEqual(json.loads(self.state.read_text()), {})

    def rewrite(self, **changes):
        with tarfile.open(self.path) as archive:
            members = {m.name: archive.extractfile(m).read() for m in archive}
        with tarfile.open(self.path, "w:gz") as archive:
            for name, value in {**members, **changes}.items():
                item = tarfile.TarInfo(name)
                item.size = len(value)
                archive.addfile(item, io.BytesIO(value))
        self.checksum.write_text(f"{hashlib.sha256(self.path.read_bytes()).hexdigest()}  {self.path.name}\n")

    def test_metadata_budget(self):
        budget = images.Bounded(io.BytesIO(bytes(5 << 20)))
        for _ in range(4):
            budget.read(1 << 20)
        with self.assertRaises(images.Problem):
            budget.read(1)
        budget.accept(1024)
        self.assertEqual(len(budget.read(1024)), 1024)
        with self.assertRaises(images.Problem):
            budget.accept(images.LIMIT)

    def test_cleanup(self):
        stale = "styrimp-import-" + "a" * 24
        keep = {stale + "b:0": "", stale + ":other": "", "other:1": ""}
        self.state.write_text(json.dumps({**keep, stale + ":0": ""}))
        for number in (signal.SIGTERM, signal.SIGHUP):
            self.run_helper("load", self.path, "--version", VERSION, ok=False, TERMINATE=str(int(number)))
            self.assertEqual(json.loads(self.state.read_text()), keep)
            self.assertFalse(list(self.root.glob(images.PREFIX + "*")))
        self.assertIn("image rm styrimp-import-", self.tx.trace.read_text())

    def test_second_load_changes_nothing(self):
        tags = {"styrimp-import-" + "a" * 24 + ":0": ""}
        self.state.write_text(json.dumps(tags))
        self.run_helper("load", self.root / "wrong.tar.gz", "--version", VERSION, ok=False)
        with self.running.open("w") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX)
            self.assertIn("Another image bundle", self.run_helper("load", self.path, "--version", VERSION, ok=False))
        self.assertEqual(json.loads(self.state.read_text()), tags)

    def test_full_disk_names_the_temporary_folder(self):
        with patch.object(images, "TEMP_ROOT", self.root), patch.object(images, "RUNNING", self.running), \
                patch.object(images, "remove_leftovers"), patch.object(images, "unpack", side_effect=OSError(28, "No space left on device")):
            with self.assertRaisesRegex(images.Problem, f"No space left on device at {self.root}"):
                images.load(self.path, VERSION, TARGET, {}, False)

    def test_cleanup_directories(self):
        directory = self.root / (images.PREFIX + "abcdefgh")
        directory.mkdir()
        link = self.root / (images.PREFIX + "ijklmnop")
        link.symlink_to(directory)
        with patch.object(images, "TEMP_ROOT", self.root), patch.object(images, "RUNNING", self.running), \
                patch.object(images.guest, "output", return_value=""), \
                patch.object(images.shutil, "rmtree") as remove:
            for uid in (1000, 0):
                def attributes(path):
                    return SimpleNamespace(st_uid=uid, st_mode=original(path).st_mode)
                original = Path.lstat
                with patch.object(Path, "lstat", attributes):
                    images.cleanup_imports()
                if uid:
                    remove.assert_not_called()
                else:
                    remove.assert_called_once_with(directory)

    def test_file_errors(self):
        self.checksum.unlink()
        self.assertIn("Missing checksum", self.run_helper("load", self.path, "--version", VERSION, ok=False))
        self.path.unlink()
        self.assertIn("Missing bundle", self.run_helper("load", self.path, "--version", VERSION, ok=False))
        message = self.run_helper("create", "--version", VERSION, "--output", self.state, ok=False)
        self.assertIn(str(self.state), message)
        self.assertNotIn(images.INVALID, message)

    def test_force_is_online_only(self):
        for args in (["--force", "--images", str(self.path)], ["--images", str(self.path), "--force"]):
            result = subprocess.run(["bash", self.deploy / "update.sh", *args], env=self.tx.environment,
                                    capture_output=True, text=True)
            self.assertNotEqual(result.returncode, 0)
            self.assertIn("internet", result.stderr)
        self.assertFalse(self.tx.journal.exists())

    def test_restore_checks_before_stopping(self):
        dump = self.root / "backup.dump"
        dump.touch()
        self.tx.command("docker", """
echo "$*" >> "$SKYE_INSTALL_ROOT/calls"
case "$*" in "image inspect "*|pull*) exit 1 ;; esac
""")
        result = subprocess.run(["bash", self.deploy / "restore.sh", dump, "--yes"],
                                env=self.tx.environment, capture_output=True, text=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("Cannot fetch postgres:", result.stderr)
        self.assertNotIn("stop web api", self.tx.trace.read_text())

    def test_offline_reload_after_legacy_console_commit(self):
        self.tx.env.write_text(f"SKYE_VERSION='{VERSION}'\n")
        self.run_helper("load", self.path, "--version", VERSION)
        expected = {name.replace("styrimp-", "skye-"): value for name, value in self.configs.items()}
        self.assertEqual(json.loads(self.state.read_text()), expected)

    def test_round_trip(self):
        self.run_helper("load", self.path, "--version", VERSION)
        self.assertEqual(json.loads(self.state.read_text()), self.configs)

    def test_checksum(self):
        self.path.write_bytes(self.path.read_bytes() + b"bad")
        self.reject()
        self.checksum.unlink()
        self.reject()
        self.tx.invoke("--images", str(self.path), expect=False)
        self.assertFalse(self.tx.journal.exists())
        self.assertNotIn("stop -t", self.tx.trace.read_text())

    def test_members(self):
        original = self.path.read_bytes()
        for name in ("extra", "../escape", "/absolute"):
            self.path.write_bytes(original)
            self.rewrite(**{name: b"bad"})
            self.reject()

    def test_layer_digest(self):
        self.rewrite(**{hashlib.sha256(b"fixture").hexdigest(): b"changed"})
        self.reject()

    def test_metadata(self):
        with tarfile.open(self.path) as archive:
            original = json.load(archive.extractfile("manifest.json"))
        for changes in (dict(version="1.0.0"), dict(platform="linux/arm64"), dict(images={})):
            self.rewrite(**{"manifest.json": json.dumps({**original, **changes}).encode()})
            self.reject()

    def test_space(self):
        with patch.object(images, "TEMP_ROOT", self.root), patch.object(images, "RUNNING", self.running), \
                patch.object(images.guest, "output", return_value=str(self.root)), patch.object(images.guest, "space", return_value=1):
            with self.assertRaisesRegex(images.Problem, "Free at least"):
                images.load(self.path, VERSION, TARGET, {}, False)

    def test_load_failure_and_changed_id(self):
        for key in ("LOAD_FAIL", "WRONG_ID"):
            self.run_helper("load", self.path, "--version", VERSION, ok=False, **{key: "1"})
            self.assertEqual(json.loads(self.state.read_text()), {})

    def test_partial_tag_promotion_is_undone(self):
        self.run_helper("load", self.path, "--version", VERSION, ok=False, FAIL_TAG="styrimp-web:" + VERSION)
        self.assertEqual(json.loads(self.state.read_text()), {})

    def test_default_stages_dependencies_before_drain(self):
        calls = self.tx.invoke(FAIL="drain", expect=False)
        for tag in images.LOCK["runtime"]:
            self.assertLess(calls.index(" build --pull api web"), calls.index("image inspect " + tag))
            self.assertLess(calls.index("pull " + tag), calls.index("--update-ready"))
        self.assertNotIn("pull --policy", calls)
        self.assertNotIn("stop -t", calls)

    def test_resume_without_bundle(self):
        self.tx.invoke("--images", str(self.path), CUT="commit", expect=False)
        self.assertEqual(self.tx.journal.read_text().strip(), "commit")
        self.path.unlink()
        calls = self.tx.invoke("--resume")
        self.tx.assert_version(VERSION)
        self.assertNotIn(" build --pull", calls)
        self.assertNotIn("pull --policy", calls)
        self.assertIn("up --no-build --pull never", calls)
        self.assertNotIn("run --pull", calls)
        self.assertEqual(calls.count("load -i"), 1)
        tags = json.loads(self.state.read_text())
        for name, value in self.configs.items():
            self.assertEqual(tags[name], value)

    def test_rollback(self):
        calls = self.tx.invoke("--images", str(self.path), FAIL="trial", expect=False)
        self.tx.assert_version(self.tx.old)
        self.assertIn("pg_restore -U", calls)
        self.assertNotIn("styrimp-api:" + VERSION, json.loads(self.state.read_text()))


if __name__ == "__main__":
    unittest.main()
