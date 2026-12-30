#!/usr/bin/env python3
"""Protocol and transaction tests. No root, service manager, containers or Internet."""
import base64
import contextlib
import fcntl
import hashlib
import http.client
from http.server import BaseHTTPRequestHandler, HTTPServer
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import tempfile
import threading
import time
import unittest
from unittest.mock import patch

DEPLOY = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(Path(__file__).resolve().parent))
sys.path.insert(0, str(DEPLOY))
sys.dont_write_bytecode = True
import updater as u

TOKEN = "fixture_read_only"
VERSION = "0.2.0"
NAME = f"styrimp-{VERSION}"
TRANSITION = (("0.4.22", "tgz"), ("0.4.21", "tgz"), ("0.4.20", "tar.gz"), ("0.4.19", "tar.gz"))


def package(extra=None, version=VERSION):
    output = io.BytesIO()
    with tarfile.open(fileobj=output, mode="w:gz") as archive:
        files = [(f"deploy/{p.name}", b"script") for p in DEPLOY.iterdir() if p.is_file()]
        for name, body in [("VERSION", version.encode()), *files]:
            member = tarfile.TarInfo(NAME + "/" + name)
            member.size = len(body)
            archive.addfile(member, io.BytesIO(body))
        if extra:
            archive.addfile(extra)
    return output.getvalue()


def release(data, version=VERSION, suffix="tar.gz", release_id=45):
    digest = hashlib.sha256(data).hexdigest()
    filename = f"styrimp-{version}.{suffix}"
    proof = f"{digest}  {filename}\n".encode()
    return dict(id=release_id, tag_name="v" + version, draft=False, prerelease=False, body="Notes",
                assets=[dict(id=11, name=filename, state="uploaded", size=len(data),
                             digest="sha256:" + digest),
                        dict(id=12, name=filename + ".sha256", state="uploaded", size=len(proof))]), proof


def tagged_script(version, name="updater.py"):
    result = subprocess.run(["git", "show", f"v{version}:deploy/{name}"], cwd=DEPLOY, capture_output=True)
    if result.returncode:
        shallow = subprocess.check_output(["git", "rev-parse", "--is-shallow-repository"], cwd=DEPLOY)
        if shallow.strip() == b"true":
            raise unittest.SkipTest("Release tags unavailable in a shallow checkout")
        raise AssertionError(f"Missing release helper v{version}:deploy/{name}")
    return result.stdout


def driver(source):
    module = {"__name__": "installed_updater"}
    exec(compile(source, "updater.py", "exec"), module)
    return module


class ReleaseFeed:
    """Synthetic release pages and bytes. Use the actual selection, digest and unpack code."""
    def __init__(self):
        self.items, self.files = [], {}

    def add(self, version, suffix, tree):
        output = io.BytesIO()
        with tarfile.open(fileobj=output, mode="w:gz") as archive:
            archive.add(tree, arcname="styrimp-" + version)
        data = output.getvalue()
        item, checksum = release(data, version, suffix, len(self.items) + 1)
        self.items.append(item)
        for asset, body in zip(item["assets"], (data, checksum)):
            asset["id"] = 100 + len(self.files)
            self.files["/releases/assets/" + str(asset["id"])] = body

    def get(self, path, limit, output=None):
        if path == "/releases?per_page=100&page=1":
            # Keep the preparation release on the next page, behind the new release and companions.
            return json.dumps([self.items[0]] + [dict(prerelease=True)] * 99).encode()
        if path == "/releases?per_page=100&page=2":
            return json.dumps(self.items[1:]).encode()
        if path in self.files:
            body = self.files[path]
            if len(body) != limit:
                raise AssertionError("Asset size mismatch")
            if output is None:
                return body
            output.write(body)
            return hashlib.sha256(body).hexdigest()
        return json.dumps(next(i for i in self.items if path == "/releases/" + str(i["id"]))).encode()


class Temporary(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.inbox = self.root / "update/inbox"
        self.inbox.mkdir(parents=True, mode=0o700)
        self.private = self.root / ".updater"
        self.private.mkdir(mode=0o700)
        self.request = self.inbox / "request.json"
        self.env = self.root / "skye.env"
        self.env.write_text(f"SKYE_VERSION='0.1.1'\nUPDATE_GITHUB_TOKEN='{TOKEN}'\n")
        self.env.chmod(0o600)
        self.check = {"id": "a" * 32, "action": "check"}

    def publish(self, data):
        self.request.write_bytes(data)
        self.request.chmod(0o600)


class Protocol(Temporary):
    def test_exact_json(self):
        valid = dict(self.check, action="install", version=VERSION, releaseId=12)
        self.assertEqual(u.parse_request(json.dumps(valid).encode()), valid)
        for change in (dict(id="bad"), dict(action="upgrade"), dict(unknown=0),
                       dict(releaseId=True), dict(releaseId=1.5), dict(releaseId=0),
                       *[dict(version=v) for v in ("1.02.3", "v1.2.3", "1.2", "1.2.3-dev.abc1234",
                                                  "1.2.3\n", "../1.2.3", None, "1.2.3;exit")]):
            with self.subTest(change=change), self.assertRaises(u.Failure):
                u.parse_request(json.dumps({**valid, **change}).encode())
        for data in [b"{}", b"null", b'{"action":"check","action":"check","id":"' + b"a"*32 + b'"}',
                     b'{"id":null}', b'[]', json.dumps(valid).encode() + b"{}"]:
            with self.assertRaises(u.Failure):
                u.parse_request(data)

    def test_schedule_is_strict_idempotent_and_never_touches_a_prepared_release(self):
        request = dict(self.check, action="schedule", enabled=False)
        self.assertEqual(u.parse_request(json.dumps(request).encode()), request)
        for change in (dict(enabled=1), dict(enabled=None), dict(enabled="false"), dict(version="1.0.0"), dict(command="install")):
            with self.assertRaises(u.Failure):
                u.parse_request(json.dumps({**request, **change}).encode())
        host = u.Updater(self.root)
        host.reset()
        host.data.update(state="prepared", pending=request, requestId=request["id"])
        host.package.write_bytes(b"prepared")
        host.publish()
        with patch.object(subprocess, "run") as call:
            call.side_effect = [subprocess.CompletedProcess([], rc) for rc in (0, 1, 1)]
            self.assertTrue(u.Updater(self.root).recover())
            self.assertEqual(call.call_args_list[0].args[0], ["systemctl", "disable", "--now", "styrimp-updater.timer"])
            self.assertEqual(call.call_count, 3)
        self.assertEqual(u.read(host.exchange / "checks.json"), {"enabled": False})
        self.assertEqual(u.read(host.status)["lastResult"]["action"], "schedule")
        self.assertEqual(u.read(host.status)["state"], "prepared")
        self.assertEqual(host.package.read_bytes(), b"prepared")
        self.assertFalse(u.Updater(self.root).recover())

    def test_schedule_keeps_the_reason_of_an_earlier_failure(self):
        host = u.Updater(self.root)
        host.reset()
        for codes, cause in (((0, 0, 0), None), ((1, 1, 1), "schedule")):
            request = dict(self.check, action="schedule", enabled=True)
            host.data.update(state="failed", cause="migrate", pending=request, requestId=request["id"])
            with patch.object(subprocess, "run", side_effect=[subprocess.CompletedProcess([], rc) for rc in codes]):
                host.schedule(True)
            status = u.read(host.status)
            self.assertEqual((status["state"], status["cause"]), ("failed", "migrate"))
            self.assertEqual((status["lastResult"]["action"], status["lastResult"]["cause"]), ("schedule", cause))

    def test_schedule_enables_only_the_check_timer_and_consumes_the_request_once(self):
        request = dict(self.check, action="schedule", enabled=True)
        with patch.object(u, "claim", lambda inbox, private: claim(inbox, private, os.getuid())), \
                patch.object(subprocess, "run", return_value=subprocess.CompletedProcess([], 0)) as call, \
                patch.object(u.Updater, "execute", side_effect=AssertionError("unexpected update")):
            for _ in range(2):
                self.publish(json.dumps(request).encode())
                u.Updater(self.root).run("run", -1)
                self.assertFalse(self.request.exists())
            self.assertEqual(call.call_args_list[0].args[0], ["systemctl", "enable", "--now", "styrimp-updater.timer"])
            self.assertEqual(call.call_count, 3)
        self.assertEqual(u.read(self.root / "update/checks.json"), {"enabled": True})

    def test_source_request(self):
        valid = dict(self.check, action="source", token=TOKEN)
        self.assertEqual(u.parse_request(json.dumps(valid).encode()), valid)
        self.assertEqual(u.parse_request(json.dumps({**valid, "token": ""}).encode())["token"], "")
        for change in (dict(token=None), dict(token="a'b"), dict(token="a\nSKYE_VERSION=1"), dict(token="a" * 513),
                       dict(repository="owner/repo"), dict(version=VERSION), dict(LICENSES_PROVIDER_WRITES_ENABLED="true")):
            with self.subTest(change=change), self.assertRaises(u.Failure):
                u.parse_request(json.dumps({**valid, **change}).encode())
        with self.assertRaises(u.Failure):
            u.parse_request(json.dumps(dict(self.check, token=TOKEN)).encode())

    def test_unsafe_inbox_entries(self):
        def reject():
            with self.assertRaises(u.Failure):
                u.claim(self.inbox, self.private, os.getuid())
            self.assertFalse(os.path.lexists(self.request))
        self.request.symlink_to(self.env)
        reject()
        os.link(self.env, self.request)
        reject()
        os.mkfifo(self.request)
        reject()
        self.publish(b" " * 4097)
        reject()
        self.publish(json.dumps(self.check).encode())
        self.request.chmod(0o644)
        reject()
        self.assertIn(TOKEN, self.env.read_text())

    def test_owner_of_directory_and_file(self):
        self.publish(json.dumps(self.check).encode())
        with self.assertRaises(u.Failure):
            u.claim(self.inbox, self.private, os.getuid() + 1)
        real_stat = os.fstat

        def other_owner(fd):
            info = real_stat(fd)
            if info.st_ino == self.inbox.stat().st_ino:
                return info
            values = list(info)
            values[4] += 1
            return os.stat_result(values)
        with patch.object(os, "fstat", other_owner), self.assertRaises(u.Failure):
            u.claim(self.inbox, self.private, os.getuid())

    def test_order(self):
        for candidate, installed, expected in [
            ("0.2.0", "0.2.0-dev.abc1234", True), ("0.1.9", "0.2.0-dev.abc1234", False),
            ("0.2.0", "0.2.0", False), ("0.10.0", "0.9.9", True), ("1.2.3", "unknown", False),
            ("1.2.3-rc.1", "1.2.2", False), ("0.2.0", "0.2.0-dev.bad", False),
        ]:
            self.assertEqual(u.newer(candidate, installed), expected)

    def test_untrusted_archive(self):
        for i, (name, kind, mode) in enumerate([
            ("/root", b"0", 0o644), (NAME + "/../out", b"0", 0o644), ("extra/file", b"0", 0o644),
            (NAME + "/VERSION", b"0", 0o644), (NAME + "/file", b"0", 0o4755), (NAME + "/dir", b"5", 0o2755),
            *[(NAME + "/bad", k, 0o644) for k in (b"1", b"2", b"3", b"4", b"6")],
        ]):
            member = tarfile.TarInfo(name)
            member.type, member.mode, member.linkname = kind, mode, "target"
            self.request.write_bytes(package(member))
            with self.subTest(name=name, kind=kind), self.assertRaises(u.Failure):
                u.unpack(self.request, self.private / str(i), VERSION)
        self.request.write_bytes(package(version="0.2.1"))
        with self.assertRaises(u.Failure):
            u.unpack(self.request, self.private / "mismatch", VERSION)
        self.request.write_bytes(package())
        for setting in ("MAX_FILES", "TREE_LIMIT"):
            with patch.object(u, setting, 2), self.assertRaises(u.Failure):
                u.unpack(self.request, self.private / setting, VERSION)

    def test_archive_transition(self):
        releases = [release(b"fixture", version, suffix)[0] for version, suffix in TRANSITION]
        github = u.GitHub("example/repo", TOKEN)
        with patch.object(github, "metadata", return_value=releases):
            for installed in ("0.4.18", "0.4.19-dev.abc1234"):
                self.assertEqual(github.latest(installed)["version"], "0.4.20")
            for installed in ("0.4.19", "0.4.20-dev.abc1234", "0.4.20"):
                self.assertEqual(github.latest(installed)["version"], "0.4.22")
            releases.pop(2)  # Only 0.4.19 is available for preparation.
            self.assertEqual(github.latest("0.4.18")["version"], "0.4.19")
            releases.pop()
            self.assertIsNone(github.latest("0.4.18"))

    def test_missing_release_helper_fails_in_a_full_checkout(self):
        missing = subprocess.CompletedProcess([], 1)
        with patch.object(subprocess, "run", return_value=missing), patch.object(subprocess, "check_output", return_value=b"false"):
            with self.assertRaisesRegex(AssertionError, "Missing release helper"):
                tagged_script("0.4.18")

    def test_released_updaters_download_only_preparation(self):
        feed = ReleaseFeed()
        for version, suffix in TRANSITION:
            tree = self.root / version
            shutil.copytree(DEPLOY, tree / "deploy", ignore=shutil.ignore_patterns("tests", "__pycache__"))
            (tree / "VERSION").write_text(version)
            feed.add(version, suffix, tree)
        for patch_number in range(1, 19):
            version = f"0.4.{patch_number}"
            with self.subTest(version=version):
                old = driver(tagged_script(version))
                github = old["GitHub"]("example/repo", TOKEN)
                with patch.object(github, "get", feed.get):
                    self.assertIsNone(old["candidate"](feed.items[0]))
                    self.assertIsNone(old["candidate"](feed.items[1]))
                    offer = github.latest(version)
                    self.assertEqual(offer["version"], "0.4.20")
                    github.download(offer, self.request)
                    tree = old["unpack"](self.request, self.private / version, "0.4.20")
                    self.assertEqual((tree / "VERSION").read_text(), "0.4.20")

        # 0.4.19 already understands .tgz. Use the current helper for the unpublished 0.4.20.
        for version, helper in (("0.4.19", driver(tagged_script("0.4.19"))["GitHub"]), ("0.4.20", u.GitHub)):
            github = helper("example/repo", TOKEN)
            with self.subTest(version=version), patch.object(github, "get", feed.get):
                self.assertEqual(github.latest(version)["version"], "0.4.22")

    def test_tgz_download_requires_a_matching_checksum_name(self):
        data = package()
        item, proof = release(data)
        for asset in item["assets"]:
            asset["name"] = asset["name"].replace(".tar.gz", ".tgz")
        github = u.GitHub("example/repo", TOKEN)
        def download(path, size, stream=None):
            if stream is None:
                return proof
            stream.write(data)
            return hashlib.sha256(data).hexdigest()
        with patch.object(github, "metadata", return_value=item), patch.object(github, "get", download):
            with self.assertRaises(u.Failure):
                github.download(u.candidate(item), self.request)
            proof = proof.replace(b".tar.gz", b".tgz")
            item["assets"][1]["size"] = len(proof)
            github.download(u.candidate(item), self.request)
            self.assertEqual(self.request.read_bytes(), data)

    def test_release_selection(self):
        item, _ = release(package())
        self.assertEqual(u.candidate(item)["version"], VERSION)
        for change in [dict(draft=True), dict(prerelease=True), dict(tag_name="0.2.0"), dict(tag_name="v0.2.0-rc"),
                       dict(assets=item["assets"][:1]), dict(assets=item["assets"] * 2),
                       dict(assets=[dict(item["assets"][0], digest=""), item["assets"][1]])]:
            self.assertIsNone(u.candidate({**item, **change}))

    def test_recovery_retires_pending_claim_before_another_request(self):
        host = u.Updater(self.root)
        host.reset()
        host.data.update(pending=self.check, requestId=self.check["id"])
        host.publish()
        (self.private / "claimed").write_text(json.dumps(self.check))
        self.assertTrue(u.Updater(self.root).recover())
        self.assertFalse((self.private / "claimed").exists())
        self.assertTrue((self.private / "receipts" / self.check["id"]).exists())
        self.assertEqual(u.read(host.status)["lastResult"]["cause"], "interrupted")

    def test_legacy_unconfigured_recovers_without_enabling_daily_checks(self):
        self.env.write_text("SKYE_VERSION='0.1.1'\n")
        updater = u.Updater(self.root)
        updater.reset()
        updater.finish("unconfigured")
        with patch.object(u, "claim", return_value=None), patch.object(subprocess, "run") as timer, \
                patch.object(u.GitHub, "latest") as latest:
            timer.return_value.returncode = 1
            u.Updater(self.root).run("run", -1)
            timer.assert_called_once_with(["systemctl", "is-enabled", "--quiet", "styrimp-updater.timer"])
            latest.assert_not_called()
        status = u.read(updater.status)
        self.assertEqual((status["state"], status["connected"], status["tokenStored"]), ("ready", True, False))


class Source(Temporary):
    def setUp(self):
        super().setUp()
        self.data = package()
        self.item, self.proof = release(self.data)
        self.visits = []
        self.redirect = "https://release-assets.githubusercontent.com/download"
        self.limited = False
        self.refused = ""
        self.missing = False
        fixture = self

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *args):
                pass

            def do_GET(self):
                fixture.visits.append((self.path, self.headers.get("Authorization"), self.headers.get("Referer")))
                if fixture.missing:
                    self.send_response(404)
                    self.end_headers()
                    return
                if fixture.limited:
                    self.send_response(429)
                    self.send_header("Retry-After", "90")
                    self.end_headers()
                    return
                if self.headers.get("Authorization") == "Bearer " + fixture.refused:
                    self.send_response(401)
                    self.end_headers()
                    return
                if self.path.endswith("/assets/11"):
                    self.send_response(302)
                    self.send_header("Location", fixture.redirect)
                    self.end_headers()
                    return
                if self.path.endswith("/assets/12"):
                    data = fixture.proof
                elif self.path == "/download":
                    data = fixture.data
                elif self.path.endswith("/45"):
                    data = json.dumps(fixture.item).encode()
                else:
                    data = json.dumps([fixture.item]).encode()
                self.send_response(200)
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)

        server = HTTPServer(("127.0.0.1", 0), Handler)
        self.addCleanup(server.server_close)
        thread = threading.Thread(target=server.serve_forever, args=(0.02,))
        thread.start()
        self.addCleanup(thread.join)
        self.addCleanup(server.shutdown)

        def connect(host, timeout):
            self.assertIn(host, {u.API, *u.ASSETS})
            return http.client.HTTPConnection(*server.server_address, timeout=timeout)
        self.patch = patch.object(http.client, "HTTPSConnection", connect)
        self.patch.start()
        self.addCleanup(self.patch.stop)
        self.github = u.GitHub("owner/repo", TOKEN)

    def test_progress_is_transient_and_publication_errors_do_not_stop_the_download(self):
        host = u.Updater(self.root)
        host.reset()
        host.execute(self.check)
        prepare = dict(self.check, action="prepare", version=VERSION, releaseId=45)
        publish = host.publish_status
        samples = []

        def observe(progress=None):
            publish(progress)
            if progress:
                samples.append(u.read(host.status)["progress"])
                raise OSError("sample unavailable")

        with patch.object(host, "publish_status", observe):
            host.execute(prepare)
        self.assertEqual(len(samples), 1)
        self.assertEqual(set(samples[0]), {"done", "total"})
        self.assertTrue(0 < samples[0]["done"] <= samples[0]["total"] == len(self.data))
        self.assertEqual(u.read(host.status)["state"], "prepared")
        self.assertNotIn("progress", u.read(host.status))
        self.assertNotIn("progress", u.read(host.record))
        host.data.update(state="preparing", pending=prepare)
        host.publish()
        host.publish_status(samples[0])
        u.Updater(self.root).recover()
        self.assertNotIn("progress", u.read(host.status))

    def test_redaction_precedes_the_notes_boundary(self):
        self.item["body"] = "x" * 16372 + TOKEN + "more"
        offer = self.github.latest("0.1.1")
        self.assertTrue(offer["notesTruncated"])
        self.assertTrue(offer["notes"].endswith("[redacted]mo"))

    def test_sample_syncs_file_only_and_boot_republishes_status(self):
        host = u.Updater(self.root)
        host.reset()
        with patch.object(os, "fsync") as sync, patch.object(u, "fsync_dir") as directory:
            host.publish_status(dict(done=1, total=2))
            sync.assert_called_once()
            directory.assert_not_called()
        host.status.write_text("")
        u.Updater(self.root).run("recover", -1)
        self.assertEqual(u.read(host.status)["state"], "ready")
        self.assertNotIn("progress", u.read(host.status))

    def test_truncation_uses_utf8_bytes_and_installed_notes_survive_a_check(self):
        self.item["body"] = "x" * 16383 + "€"
        host = u.Updater(self.root)
        host.reset()
        host.execute(self.check)
        offer = u.read(host.status)["release"]
        self.assertTrue(offer["notesTruncated"])
        self.assertEqual(offer["notes"], "x" * 16383)
        self.env.write_text(f"SKYE_VERSION='{VERSION}'\n")
        host.journal.write_text("complete")
        host.install_result()
        self.assertEqual(u.read(host.status)["installedRelease"], offer)
        u.Updater(self.root).execute(self.check)
        status = u.read(host.status)
        self.assertEqual(status["state"], "current")
        self.assertEqual(status["installedRelease"], offer)
        self.env.write_text("SKYE_VERSION='0.1.1'\n")
        u.Updater(self.root).reset()
        self.assertNotIn("installedRelease", u.read(host.status))

    def test_anonymous_daily_check_prepare_and_install(self):
        self.env.write_text("SKYE_VERSION='0.1.1'\n")
        host = u.Updater(self.root)
        with patch.object(u, "claim", return_value=None), patch.object(subprocess, "run") as timer:
            timer.return_value.returncode = 0
            host.run("run", -1)
        self.assertEqual(u.read(host.status)["state"], "available")
        selection = dict(self.check, version=VERSION, releaseId=45)
        u.Updater(self.root).execute(dict(selection, action="prepare"))
        status = u.read(host.status)
        self.assertEqual((status["state"], status["release"]["notes"]), ("prepared", "Notes"))
        self.assertEqual(self.visits[-1][0], "/download")
        self.assertTrue(all(auth is None for _, auth, _ in self.visits))
        with patch.object(u.Updater, "run_script") as install:
            u.Updater(self.root).execute(dict(selection, action="install"))
            install.assert_called_once()

    def test_anonymous_check_distinguishes_missing_repository_and_rate_limit(self):
        self.env.write_text("SKYE_VERSION='0.1.1'\n")
        host = u.Updater(self.root)
        host.reset()
        self.missing = True
        host.execute(self.check)
        self.assertEqual(host.data["cause"], "repository")
        self.missing, self.limited = False, True
        host.execute(self.check)
        self.assertEqual(host.data["cause"], "limited")

    def test_expired_token_is_named_and_a_removed_release_is_not_an_access_problem(self):
        item = self.github.latest("0.1.0")
        self.refused = TOKEN
        with self.assertRaises(u.Failure) as error:
            self.github.download(item, self.request)
        self.assertEqual(error.exception.cause, "access")
        self.missing = True
        for token in (TOKEN, ""):
            with self.assertRaises(u.Failure) as error:
                u.GitHub("owner/repo", token).download(item, self.request)
            self.assertEqual(error.exception.cause, "source")

    def test_redirect_allows_only_https_assets_and_never_authenticates(self):
        item = self.github.latest("0.1.0")
        self.github.download(item, self.request)
        self.assertEqual(self.request.read_bytes(), self.data)
        self.assertEqual(self.visits[-1], ("/download", None, None))
        self.assertTrue(all(auth == "Bearer " + TOKEN for _, auth, _ in self.visits[:-1]))
        for target in ["http://objects.githubusercontent.com/file", "https://api.github.com/file",
                       "https://outside.invalid/file", "https://a@objects.githubusercontent.com/file",
                       "https://objects.githubusercontent.com:443/file"]:
            self.redirect = target
            with self.assertRaises(u.Failure):
                self.github.download(item, self.request)

    def test_both_digests_and_sizes(self):
        item = self.github.latest("0.1.0")
        self.data = bytes(len(self.data))
        with self.assertRaises(u.Failure):
            self.github.download(item, self.request)
        self.proof = b"!" * len(self.proof)
        with self.assertRaises(u.Failure):
            self.github.download(item, self.request)
        self.assertTrue(self.visits[-1][0].endswith("/12"))
        self.item["assets"][0]["size"] += 1
        with self.assertRaises(u.Failure):
            self.github.download(item, self.request)

    def test_rate_limit_survives_restart(self):
        self.limited = True
        updater = u.Updater(self.root)
        updater.reset()
        updater.execute(self.check)
        self.assertGreater(updater.data["retry"], time.time() + 80)
        u.Updater(self.root).execute(self.check)
        self.assertEqual(len(self.visits), 1)

    def test_check_prepare_cancel_replay_and_output(self):
        updater = u.Updater(self.root)
        self.item["body"] = "Read " + TOKEN
        updater.reset()
        output = io.StringIO()
        with patch.object(u, "claim", lambda inbox, private: claim(inbox, private, os.getuid())), \
                contextlib.redirect_stderr(output), contextlib.redirect_stdout(output):
            for number, action, state in [(1, "check", "available"), (2, "prepare", "prepared"),
                                          (3, "cancel", "available"), (2, "prepare", "available")]:
                request = dict(id=str(number) * 32, action=action)
                if action != "check":
                    request.update(version=VERSION, releaseId=45)
                self.publish(json.dumps(request).encode())
                updater.run("run", -1)
                self.assertEqual(u.read(updater.status)["state"], state)
                self.assertFalse(self.request.exists())
                self.assertNotIn(TOKEN, updater.status.read_text())
                self.assertNotIn(TOKEN, updater.record.read_text())
        self.assertNotIn(TOKEN, output.getvalue())
        self.assertFalse(updater.package.exists())

    def send(self, number, token):
        """One console request, handled by a fresh helper process as in production."""
        self.inbox.chmod(0o2700)
        self.publish(json.dumps(dict(id=str(number) * 32, action="source", token=token)).encode())
        with patch.object(u, "claim", lambda inbox, private: claim(inbox, private, os.getuid())):
            u.Updater(self.root).run("run", -1)
        status = u.read(self.root / "update/status.json")
        self.assertEqual(status["lastResult"]["id"], str(number) * 32)
        self.assertFalse((self.private / "claimed").exists())
        # The token may only ever be in skye.env.
        for path in self.root.rglob("*"):
            if path.is_file() and path != self.env:
                self.assertNotIn(b"github_pat_", path.read_bytes(), path)
        return status

    def test_connect_checks_a_token_before_it_replaces_the_working_one(self):
        base = "SKYE_VERSION='0.1.1'\nUPDATE_REPOSITORY='owner/repo'\nOTHER='kept'\n"
        self.env.write_text(base)
        first, second, self.refused = "github_pat_first", "github_pat_second", "github_pat_refused"
        updater = u.Updater(self.root)
        updater.reset()
        status = self.send(1, self.refused)
        self.assertEqual((status["state"], status["cause"], status["connected"]), ("ready", "access", True))
        self.assertEqual(self.env.read_text(), base)
        status = self.send(2, first)
        self.assertEqual((status["state"], status["cause"], status["connected"]), ("available", None, True))
        self.assertTrue(status["tokenStored"])
        self.assertEqual(status["repository"], "owner/repo")
        self.assertEqual(self.env.read_text(), base + f"UPDATE_GITHUB_TOKEN='{first}'\n")
        self.assertEqual(self.env.stat().st_mode & 0o777, 0o600)
        status = self.send(3, self.refused)
        self.assertEqual((status["state"], status["lastResult"]["cause"]), ("available", "access"))
        self.assertIn(first, self.env.read_text())
        self.send(4, second)
        self.assertNotIn(first, self.env.read_text())
        held = u.Updater(self.root)
        held.data["state"] = "prepared"
        held.publish()
        status = self.send(5, first)
        self.assertEqual((status["state"], status["lastResult"]["cause"]), ("prepared", "changed"))
        self.assertIn(second, self.env.read_text())
        held.finish("available")
        status = self.send(6, "")
        self.assertEqual((status["state"], status["connected"], status["release"]), ("ready", True, None))
        self.assertFalse(status["tokenStored"])
        self.assertNotIn(second, self.env.read_text())
        self.item["draft"] = True
        u.Updater(self.root).execute(self.check)
        self.assertEqual(u.read(updater.status)["state"], "current")
        self.assertIsNone(self.visits[-1][1])
        self.assertTrue(all(path.startswith("/repos/owner/repo/") for path, *_ in self.visits))

    def test_connect_respects_the_retry_time_but_disconnect_does_not_wait(self):
        u.Updater(self.root).reset()
        self.limited = True
        status = self.send(1, "github_pat_new")
        self.assertEqual(status["lastResult"]["cause"], "limited")
        self.assertIsNotNone(status["retryAt"])
        self.limited = False
        self.send(2, "github_pat_new")
        self.assertEqual(len(self.visits), 1)
        status = self.send(3, "")
        self.assertEqual((status["state"], status["connected"]), ("ready", True))
        self.assertIsNotNone(status["retryAt"])

    def test_interrupted_disconnect_keeps_the_retry_time(self):
        updater = u.Updater(self.root)
        updater.reset()
        updater.data["retry"] = time.time() + 90
        updater.publish()
        real = os.replace

        def replace(source, target):
            real(source, target)
            if target == self.env:
                raise KeyboardInterrupt
        with patch.object(os, "replace", replace), self.assertRaises(KeyboardInterrupt):
            self.send(1, "")
        u.Updater(self.root).run("recover", -1)
        status = u.read(updater.status)
        self.assertEqual((status["state"], status["connected"]), ("ready", True))
        self.assertIsNotNone(status["retryAt"])

    def test_interrupted_connect_leaves_no_token_and_reports_what_is_saved(self):
        before = self.env.read_text()
        real, partial = os.replace, self.root / "skye.env.new"

        def fail(error, after):
            def replace(source, target):
                if target != self.env:
                    return real(source, target)
                if after:
                    real(source, target)
                raise error
            return patch.object(os, "replace", replace)

        u.Updater(self.root).reset()
        with fail(OSError(), False):
            status = self.send(1, "github_pat_new")
        self.assertEqual((status["lastResult"]["cause"], status["connected"]), ("source", True))
        self.assertEqual((self.env.read_text(), partial.exists()), (before, False))
        # The new token is on disk although the save reported an error.
        with fail(OSError(), True):
            status = self.send(2, "github_pat_new")
        self.assertEqual((status["state"], status["release"], status["connected"]), ("ready", None, True))
        # Power loss right after the replacement, on a first connection.
        self.env.write_text("SKYE_VERSION='0.1.1'\n")
        u.Updater(self.root).reset()
        with fail(KeyboardInterrupt(), True), self.assertRaises(KeyboardInterrupt):
            self.send(3, "github_pat_new")
        partial.write_text("github_pat_new")
        (self.inbox / ("d" * 32 + ".tmp")).write_text("github_pat_new")
        (self.inbox / "certificate.tmp").write_text("not ours")
        u.Updater(self.root).run("recover", -1)
        status = u.read(self.root / "update/status.json")
        self.assertEqual((status["state"], status["connected"], status["lastResult"]["cause"]), ("ready", True, "interrupted"))
        self.assertFalse(partial.exists())
        self.assertEqual([path.name for path in self.inbox.iterdir()], ["certificate.tmp"])


claim = u.claim

class Transaction(Temporary):
    """Run the actual Bash driver. Only Docker, units, ownership, clock delays and flushes are fake."""
    old = "0.2.0-dev.abc1234"

    def setUp(self):
        super().setUp()
        self.source = self.root / "source"
        self.copy_release(self.source, VERSION)
        self.copy_release(self.root / "releases" / self.old, self.old)
        self.current = self.root / "current"
        self.current.symlink_to("releases/" + self.old)
        self.trace = self.root / "calls"
        self.journal = self.private / "journal"
        self.calls = self.root / "bin"
        self.calls.mkdir()
        self.command("id", 'echo 0')
        self.command("sleep", "exit 0")
        # Fast test runs may start two distinct transactions within a second.
        self.command("date", '''
if [[ "$*" != "-u +%Y%m%d-%H%M%S" ]]; then exec /usr/bin/date "$@"; fi
clock="$SKYE_INSTALL_ROOT/clock"
second=0
if [[ -f "$clock" ]]; then second=$(< "$clock"); fi
echo "$((second + 1))" > "$clock"
exec /usr/bin/date -d "@$((1767225600 + second))" "$@"
''')
        self.command("sync", '''
# Inject a power cut immediately after a journal transition, without killing a process.
if [[ -f "$SKYE_INSTALL_ROOT/.updater/journal" && -n "${CUT:-}" ]]; then
  [[ "$(< "$SKYE_INSTALL_ROOT/.updater/journal")" != "$CUT" ]] || exit 80
fi
''')
        self.command("systemctl", '''
echo "systemctl $*" >> "$SKYE_INSTALL_ROOT/calls"
[[ -z "${NO_SYSTEMD:-}" ]]
''')
        self.command("install", '''
if [[ "${!#}" = /etc/* ]]; then
  echo "unit ${!#}" >> "$SKYE_INSTALL_ROOT/calls"
  exit 0
fi
[[ "${!#}" = "$SKYE_INSTALL_ROOT/"* ]] || exit 1
if [[ "$*" == *"-g 1654"* ]]; then mkdir -p "${!#}"; chmod 700 "${!#}"; exit; fi
exec /usr/bin/install "$@"
''')
        self.command("docker", '''
root=$SKYE_INSTALL_ROOT
phase=none
if [[ -f "$root/.updater/journal" ]]; then phase=$(< "$root/.updater/journal"); fi
if [[ -n "${UPDATE_GITHUB_TOKEN+x}" || "$*" == *fixture_read_only* ]]; then
  echo leaked >> "$root/calls"
  exit 1
fi
echo "$phase ${STYRIMP_VERSION:-normal} $*" >> "$root/calls"
for ((i=1; i<=$#; i++)); do
  if [[ "${!i}" = "--env-file" ]]; then
    ((++i))
    if grep -qE 'UPDATE_|fixture_read_only' "${!i}"; then echo leaked >> "$root/calls"; exit 1; fi
  fi
done
if [[ ",${FAIL:-}," = *",$phase,"* && "$*" != "compose version" && "$*" != info ]]; then exit 1; fi
case "$*" in
  "context show") echo default ;;
  "info -f "*) echo "$root" ;;
  *"-czf -"*) tar -czf - --files-from /dev/null ;;
  *" df -Pk "*) echo "x 1 1 99999999 1% /" ;;
  *" api --client-secrets staff-binding") echo "${STAFF_BINDING-installation}" ;;
  *" psql "*)
    sql=$(cat)
    [[ -z "${NO_RENAME:-}" || "$sql" != *RENAME* ]] || exit 1
    if [[ -n "${PROOF_FIXTURE:-}" && ( "$sql" == *staff_membership.confirmed* || "$sql" == *"WITH affected AS"* ) ]]; then
      while [[ "$1" != "psql" ]]; do shift; done
      shift 8
      { cat "$PROOF_FIXTURE"; echo "$sql"; } | psql -XqAt -v ON_ERROR_STOP=1 "$@"
      exit
    fi
    case "$sql" in
      *staff_membership.confirmed*)
        if [[ "$phase" == drain ]]; then echo "${DRAIN_PROOF:-${PROOF:-f}}"; else echo "${PROOF:-f}"; fi ;;
      *"WITH affected AS"*) echo "2|5|3|1" ;;
      *"count(*) FROM pg_database WHERE datname = "*) echo 1 ;;
      *pg_database_size*|*"count(*) FROM pg_database"*) echo 0 ;;
    esac ;;
  *"ACCESS_RECORD_ROOT"*) echo synthetic-record ;;
  *"pg_dump"*) echo "${DUMP:-backup}" ;;
  *"pg_restore"*) grep -q backup ;;
  *"docker-compose.yml"*"build --pull"*) touch "$root/built" ;;
  *"image tag"*) [[ -f "$root/built" ]] ;;
  "image ls "*) printf '%s\n' ${IMAGE_TAGS:-} ;;
esac
''')
        self.environment = dict(os.environ, PATH=f"{self.calls}:{os.environ['PATH']}",
                                SKYE_INSTALL_ROOT=str(self.root), SKYE_BACKUP_KEEP="1",
                                UPDATE_GITHUB_TOKEN=TOKEN, DEVICES_PROVIDER_WRITES_ENABLED="false",
                                BACKGROUND_JOBS_ENABLED="true")
        self.reset()

    def reset(self):
        self.current.unlink(missing_ok=True)
        self.current.symlink_to("releases/" + self.old)
        self.trace.write_text("")
        self.env.write_text(f"""SKYE_VERSION='{self.old}'
POSTGRES_DB='skye'
POSTGRES_USER='skye'
AZURE_AD_TENANT_ID='00000000-0000-0000-0000-000000000001'
PARTNER_CENTER_TENANT_ID='00000000-0000-0000-0000-000000000001'
AZURE_AD_CLIENT_ID='00000000-0000-0000-0000-000000000002'
UPDATE_GITHUB_TOKEN='{TOKEN}'
DEVICES_PROVIDER_WRITES_ENABLED='true'
BACKGROUND_JOBS_ENABLED='false'
CLIENT_SECRETS_ENCRYPTION_KEY='{base64.b64encode(bytes(32)).decode()}'
""")

    def copy_release(self, path, version):
        shutil.copytree(DEPLOY, path / "deploy", ignore=shutil.ignore_patterns("tests", "__pycache__"))
        (path / "VERSION").write_text(version + "\n")

    def command(self, name, script):
        path = self.calls / name
        path.write_text("#!/usr/bin/env bash\nset -eu\n" + script)
        path.chmod(0o700)

    def invoke(self, *args, source=None, expect=True, **extra):
        result = subprocess.run(["bash", str((source or self.source) / "deploy/update.sh"), *args],
                                capture_output=True, text=True, timeout=30, env={**self.environment, **extra})
        self.assertNotIn(TOKEN, result.stdout + result.stderr)
        self.assertNotIn("leaked", self.trace.read_text())
        self.assertEqual(result.returncode == 0, expect, result.stdout + result.stderr)
        return self.trace.read_text()

    def assert_version(self, version):
        self.assertEqual(self.current.resolve(), self.root / "releases" / version)
        self.assertEqual((self.current / "VERSION").read_text().strip(), version)
        env = self.env.read_text()
        key = "SKYE_VERSION" if version == self.old else "STYRIMP_VERSION"
        self.assertIn(f"{key}='{version}'", env)
        self.assertNotIn("STYRIMP_" if version == self.old else "SKYE_VERSION=", env)
        self.assertIn("DEVICES_PROVIDER_WRITES_ENABLED='true'", env)
        self.assertIn("BACKGROUND_JOBS_ENABLED='false'", env)
        self.assertNotIn("leaked", self.trace.read_text())
        self.assertFalse(self.journal.exists())

    def test_installer_keeps_source_out_of_compose_and_release(self):
        # The test root is separate from the installation used in the upgrade tests.
        from installer_fixture import simulate
        simulate(self.source, self.root / "units")
        self.command("systemd-detect-virt", "exit 1")
        install = self.root / "fresh"
        install.mkdir()
        self.command("hostname", "echo console.example.test")
        self.command("ss", "exit 0")
        answers = self.source / "private-answers"
        answers.write_text(f"""SKYE_HOSTNAME=console.example.test
SKYE_TLS_MODE=internal
AZURE_AD_TENANT_ID=00000000-0000-0000-0000-000000000001
AZURE_AD_CLIENT_ID=00000000-0000-0000-0000-000000000002
AZURE_AD_CLIENT_SECRET=fixture
PARTNER_CENTER_CLIENT_ID=00000000-0000-0000-0000-000000000003
PARTNER_CENTER_CLIENT_SECRET=fixture
UPDATE_GITHUB_TOKEN={TOKEN}
""")
        result = subprocess.run(["bash", str(self.source / "deploy/install.sh"), "--config", str(answers),
                                 "--non-interactive"], env=dict(self.environment, SKYE_INSTALL_ROOT=str(install)),
                                capture_output=True, text=True, timeout=30)
        self.assertNotIn(TOKEN, result.stdout + result.stderr)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertNotIn("leaked", (install / "calls").read_text())
        self.assertFalse((install / "current/private-answers").exists())
        self.assertEqual((install / "styrimp.env").stat().st_mode & 0o777, 0o600)
        self.assertIn(TOKEN, (install / "styrimp.env").read_text())
        self.assertNotIn("SMTP_", (install / "styrimp.env").read_text())
        self.assertEqual(u.read(install / "update/status.json")["state"], "ready")
        self.assertNotIn(TOKEN, (install / "update/status.json").read_text())
        self.assertEqual(u.read(install / "update/certificate-host.json")["hostname"], "console.example.test")
        self.assertTrue((install / "update/maintenance.lock").samefile(install / ".updater/lock"))
        self.assertIn("enable --now styrimp-certificate.path", (install / "calls").read_text())
        self.assertIn("enable --now styrimp-settings.timer", (install / "calls").read_text())
        self.assertFalse(u.read(install / "update/backup-result.json")["values"]["enabled"])

    def test_backup_driver_preflights_links_and_defers_retention_until_verification(self):
        folder = self.root / "backups"

        def backup(stamp, good=True, **extra):
            completed = subprocess.run(["bash", str(self.current / "deploy/backup.sh")], capture_output=True,
                                       text=True, env=dict(self.environment, SKYE_BACKUP_STAMP=stamp, **extra))
            self.assertEqual(completed.returncode == 0, good, completed.stdout + completed.stderr)
            self.assertNotIn(TOKEN, completed.stdout + completed.stderr)

        backup("20260101-000000")
        record = folder / "styrimp-access-20260101-000000.json"
        self.assertEqual(record.read_text(), "synthetic-record\n")
        self.assertIn(record.name, (folder / "styrimp-checksums-20260101-000000.sha256").read_text())
        previous = folder / "styrimp-db-20260101-000000.dump"
        collision = folder / "skye-env-20260102-000000.env"
        collision.symlink_to(previous)
        backup("20260102-000000", good=False)
        self.assertTrue(collision.is_symlink())
        self.assertFalse((folder / "styrimp-db-20260102-000000.dump").exists())
        backup("20260103-000000", good=False, DUMP="broken")
        self.assertEqual(previous.read_text(), "backup\n")
        self.assertFalse((self.private / "verified-20260103-000000").exists())
        backup("20260104-000000")
        self.assertFalse(previous.exists())
        self.assertFalse(record.exists())
        self.assertTrue(collision.is_symlink())
        self.assertEqual((folder / "styrimp-db-20260103-000000.dump").read_text(), "broken\n")
        self.assertTrue((self.private / "verified-20260104-000000").exists())

    def test_legacy_manual_rollback_then_upgrade(self):
        # The installed release predates the new variables and mount points.
        compose = self.current / "deploy/docker-compose.yml"
        compose.write_text("image: skye-api:${SKYE_VERSION}\n  client_secrets:/var/lib/skye/client-secrets\n")
        original = self.env.read_bytes()
        calls = self.invoke(FAIL="ready", expect=False)
        self.assertEqual(self.env.read_bytes(), original)
        self.assert_version(self.old)
        self.assertIn("pg_restore -U skye -d styrimp_restore_new", calls)
        self.assertIn("restart normal compose --project-name skye", calls)
        self.assertIn("${STORAGE_ROOT:?}", calls)
        self.assertIn("${CLIENT_SECRETS_ROOT:?}", calls)
        self.assertNotIn("/var/lib/styrimp", calls)
        calls = self.invoke()
        self.assert_version(VERSION)
        self.assertIn("image tag styrimp-api:update-trial styrimp-api:" + VERSION, calls)
        self.assertNotIn("--project-name styrimp", calls)

    def test_next_console_update_after_old_driver_refresh(self):
        # The previous driver installed the current release under legacy tags
        # and injected only SKYE_INSTALL_ROOT into the refreshed units.
        shutil.copytree(self.current / "deploy", self.private, dirs_exist_ok=True)
        host = u.Updater(self.root)
        host.reset()
        with (self.private / "lock").open("a") as lock, patch.dict(os.environ, self.environment):
            host.lock_fd = lock.fileno()
            host.run_script(self.private / "update.sh", tree=self.source)
        self.assert_version(VERSION)
        self.assertEqual(u.read(host.status)["installedVersion"], VERSION)
        calls = self.trace.read_text()
        self.assertIn("image tag styrimp-web:update-trial styrimp-web:" + VERSION, calls)
        self.assertIn("start normal compose --project-name skye", calls)
        self.assertIn("POSTGRES_DB='skye'", self.env.read_text())

    def test_manual_downgrade(self):
        for candidate, installed in (("0.1.99", self.old), ("0.2.0-dev.1234567", VERSION), ("0.9.0", "0.10.0")):
            (self.source / "VERSION").write_text(candidate)
            self.env.write_text(f"SKYE_VERSION='{installed}'\n")
            for args in ([], ["--force"]):
                result = subprocess.run(["bash", self.source / "deploy/update.sh", *args],
                                        env=self.environment, capture_output=True, text=True)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn("older than installed version", result.stderr)
                self.assertFalse(self.journal.exists())
                self.assertEqual(self.env.read_text(), f"SKYE_VERSION='{installed}'\n")

    def test_external_host_cannot_take_the_customer_name(self):
        with self.env.open("a") as stream:
            stream.write("STYRIMP_CUSTOMER_HOSTNAME='portal.example.test'\n")
        before = self.env.read_bytes()
        result = subprocess.run(["bash", self.source / "deploy/external-host.sh", "PORTAL.example.test"],
                                env=self.environment, capture_output=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(self.env.read_bytes(), before)

    def test_external_customer_callback(self):
        # A saved app is invisible to the host script, including with an empty environment pair.
        for key in (None, "CUSTOMER_PORTAL_CLIENT_ID", "CUSTOMER_PORTAL_CLIENT_SECRET"):
            if key:
                with self.env.open("a") as stream:
                    stream.write(f"{key}='customer-fixture'\n")
            result = subprocess.run(["bash", self.source / "deploy/external-host.sh", "new.example.test"],
                                    env=self.environment, check=True, capture_output=True, text=True)
            self.assertIn("https://new.example.test/api/customer-auth/callback/customer", result.stdout)
            self.assertIn("If you use customer organisation sign-in", result.stdout)
            self.assertNotIn("customer-fixture", result.stdout)

    def test_external_host_and_restore_both_archive_names(self):
        with self.env.open("a") as stream:
            stream.write("SKYE_EXTERNAL_HOSTNAME='old.example.test'\n")
        for host in ("new.example.test", "--clear"):
            subprocess.run(["bash", self.source / "deploy/external-host.sh", host],
                           env=self.environment, check=True, capture_output=True)
            self.assertNotIn("SKYE_EXTERNAL_HOSTNAME=", self.env.read_text())
            value = "" if host == "--clear" else host
            self.assertIn(f"STYRIMP_EXTERNAL_HOSTNAME='{value}'", self.env.read_text())
        for prefix in ("skye", "styrimp"):
            files = [self.root / (prefix + "-" + name) for name in
                     ("db-20260101-000000.dump", "storage-20260101-000000.tar.gz", "client-secrets-20260101-000000.tar.gz")]
            files[0].write_bytes(b"backup")
            for path in files[1:]:
                subprocess.run(["tar", "-czf", path, "--files-from", "/dev/null"], check=True)
            self.trace.write_text("")
            subprocess.run(["bash", self.source / "deploy/restore.sh", files[0], files[1],
                            "--client-secrets", files[2], "--yes"], env=self.environment, check=True, capture_output=True)
            calls = self.trace.read_text()
            self.assertIn("pg_restore -U skye -d styrimp_restore_new", calls)
            self.assertIn("${STORAGE_ROOT:?}", calls)
            self.assertIn("${CLIENT_SECRETS_ROOT:?}", calls)

    def test_manual_order_force_retention_and_timer(self):
        backups = self.root / "backups"
        backups.mkdir(mode=0o700)
        (backups / "skye-db-old.dump").write_bytes(b"old")
        calls = self.invoke()
        self.assert_version(VERSION)
        # Notifications add no required environment settings to an older installation.
        self.assertNotIn("SMTP_", self.env.read_text())
        compose = (self.current / "deploy/docker-compose.yml").read_text()
        self.assertNotIn("SMTP_", compose)
        self.assertIn("STYRIMP_PUBLIC_URL: ${STYRIMP_PUBLIC_URL:-${SKYE_PUBLIC_URL:-}}", compose)
        self.assertIn("enable --now styrimp-certificate.path", calls)
        self.assertTrue((self.private / "certificate.py").exists())
        self.assertTrue((self.private / "backups.py").exists())
        self.assertIn("pg_restore --file=/dev/null", calls)
        self.assertIn("enable --now styrimp-settings.timer", calls)
        self.assertTrue((self.root / "update/maintenance.lock").samefile(self.private / "lock"))
        tokens = ["build --pull", "--update-ready", "stop -t 300 caddy web api", "pg_dump",
                  "--exit-code-from migrate", "--force-recreate api web\n", "--entrypoint sh caddy",
                  "image tag", "--no-deps api web caddy", "exec -T caddy", "daemon-reload"]
        self.assertEqual([calls.index(key) for key in tokens], sorted(calls.index(key) for key in tokens))
        self.assertIn("enable --now styrimp-updater.timer", calls)
        self.assertTrue((self.private / "updater.py").exists())
        self.assertEqual((backups / "skye-db-old.dump").read_bytes(), b"old")
        self.assertEqual(len(list(backups.glob("*-db-*"))), 2)
        self.invoke(source=self.current, expect=False)
        self.trace.write_text("")
        calls = self.invoke("--force", source=self.current)
        self.assertNotIn("enable --now styrimp-updater.timer", calls)
        self.assert_version(VERSION)
        self.assertIn("update-trial", calls)
        self.assertNotIn("pg_restore -U", calls)

    def test_update_keeps_only_the_running_and_the_previous_version(self):
        releases = self.root / "releases"
        for name in ("0.1.0", "0.1.0.previous", "0.2.0-dev.1111111", "my-notes"):
            (releases / name).mkdir()
        (releases / "0.1.1").symlink_to(self.root / "backups")
        (self.root / "backups").mkdir(mode=0o700)
        (self.root / "backups/keep").write_text("x")
        tags = f"{VERSION} {self.old} update-trial 0.1.0 0.2.0-dev.1111111 my-build <none>"

        # A failed update still needs everything it found.
        calls = self.invoke(FAIL="trial", expect=False, IMAGE_TAGS=tags)
        self.assertNotIn("image rm", calls)
        self.assertTrue((releases / "0.1.0").exists())

        self.reset()
        calls = self.invoke(IMAGE_TAGS=tags)
        self.assert_version(VERSION)
        self.assertEqual({path.name for path in releases.iterdir()}, {VERSION, self.old, "my-notes", "0.1.1"})
        self.assertEqual((self.root / "backups/keep").read_text(), "x")
        removed = {line.split("image rm ")[1] for line in calls.splitlines() if "image rm " in line}
        self.assertEqual(removed, {f"{repo}-{part}:{tag}" for repo in ("skye", "styrimp") for part in ("api", "web")
                                   for tag in ("0.1.0", "0.2.0-dev.1111111")} | {"skye-api:update-trial", "skye-web:update-trial"})
        self.assertIn("builder prune -f --filter until=24h", calls)

        # A rebuild of the same version must keep the version before it.
        self.trace.write_text("")
        calls = self.invoke("--force", source=self.current, IMAGE_TAGS=tags)
        self.assertNotIn("image rm", calls)
        self.assertTrue((releases / self.old).exists())

    def test_manual_dev_and_missing_systemd(self):
        (self.source / "VERSION").write_text("0.3.0-dev.0000000")
        calls = self.invoke(NO_SYSTEMD="1")
        self.assert_version("0.3.0-dev.0000000")
        self.assertNotIn("daemon-reload", calls)
        self.assertFalse((self.root / "update/status.json").exists())

    def test_reject_while_device_work_running(self):
        with (self.root / "update/work.lock").open("w") as lock:
            fcntl.flock(lock, fcntl.LOCK_SH)
            calls = self.invoke(expect=False)
            self.assertNotIn("stop -t", calls)
            self.assertNotIn("pg_dump", calls)
            self.assert_version(self.old)

    def test_membership_preflight_never_stops_services(self):
        (self.source / "VERSION").write_text("0.4.21")
        shutil.copytree(DEPLOY, self.private, dirs_exist_ok=True, ignore=shutil.ignore_patterns("tests"))
        for old in ("0.4.18", "0.4.19", "0.4.20"):
            self.reset()
            self.env.write_text(self.env.read_text().replace(self.old, old))
            before = self.env.read_bytes()
            for proof in (("f", "unreadable", "t") if old == "0.4.18" else ("f", "unreadable")):
                for browser in (False, True):
                    self.trace.write_text("")
                    if browser:
                        host = u.Updater(self.root)
                        host.reset()
                        with (self.private / "lock").open("a") as lock, patch.dict(os.environ, dict(self.environment, PROOF=proof)):
                            host.lock_fd = lock.fileno()
                            host.run_script(self.private / "update.sh", tree=self.source)
                        self.assertEqual(u.read(host.status)["cause"], "staff_membership")
                    else:
                        result = subprocess.run(["bash", self.source / "deploy/update.sh"], capture_output=True,
                                                env=dict(self.environment, PROOF=proof), text=True, timeout=30)
                        self.assertEqual(result.returncode, 42)
                        if old != "0.4.18" and proof == "unreadable":
                            self.assertIn("database access", result.stderr)
                        else:
                            self.assertIn("acct", result.stderr)
                        if old == "0.4.18":
                            self.assertIn("Install 0.4.20 first", result.stderr)
                        else:
                            self.assertIn("2. Guest accounts: 5.", result.stdout)
                            self.assertIn("still running", result.stderr)
                    self.assertEqual(before, self.env.read_bytes())
                    self.assertFalse(self.journal.exists())
                    self.assertFalse((self.private / "operation").exists())
                    self.assertNotRegex(self.trace.read_text(), "stop -t|pg_dump|--exit-code-from|build --pull")

    def test_development_builds_switch_at_the_cutover(self):
        self.cutover_from("0.4.18")
        (self.source / "VERSION").write_text("0.4.20-dev.abc1234")
        self.invoke(PROOF="f")
        self.assert_version("0.4.20-dev.abc1234")
        (self.source / "VERSION").write_text("0.4.21-dev.abc1234")
        self.trace.write_text("")
        calls = self.invoke(PROOF="f", expect=False)
        self.assertNotRegex(calls, "build --pull|stop -t|pg_dump|--exit-code-from")
        self.assertIn("mode=check", calls)
        self.invoke(PROOF="t")
        self.assert_version("0.4.21-dev.abc1234")
        (self.source / "VERSION").write_text("0.4.21")
        self.trace.write_text("")
        self.assertIn("mode=later", self.invoke(PROOF="f", expect=False))

    def test_manual_upgrade_through_both_verified_archives(self):
        self.cutover_from("0.4.18")
        calls = self.invoke("--force", PROOF="t", expect=False)
        self.assertNotRegex(calls, "build --pull|stop -t|pg_dump|--exit-code-from")
        self.assert_version("0.4.18")
        for version, suffix, proof in (("0.4.20", "tar.gz", "f"), ("0.4.21", "tgz", "t")):
            (self.source / "VERSION").write_text(version)
            archive = self.root / f"styrimp-{version}.{suffix}"
            with tarfile.open(archive, "w:gz") as package_file:
                package_file.add(self.source, arcname="styrimp-" + version)
            _, checksum = release(archive.read_bytes(), version, suffix)
            Path(str(archive) + ".sha256").write_bytes(checksum)
            subprocess.run(["sha256sum", "-c", archive.name + ".sha256"], cwd=self.root, check=True, capture_output=True)
            subprocess.run(["tar", "-xzf", archive], cwd=self.root, check=True)
            self.invoke(source=self.root / ("styrimp-" + version), PROOF=proof)
            self.assert_version(version)

    @unittest.skipUnless(os.environ.get("STYRIMP_TEST_PSQL") == "1", "Requires local test psql with PG* variables")
    def test_membership_preflight_reads_postgres(self):
        (self.source / "VERSION").write_text("0.4.21")
        shutil.copytree(DEPLOY, self.private, dirs_exist_ok=True, ignore=shutil.ignore_patterns("tests"))
        tenant = "00000000-0000-0000-0000-000000000001"
        app = "00000000-0000-0000-0000-000000000002"
        fixture = self.root / "fixture.sql"
        environment = dict(self.environment, PROOF_FIXTURE=str(fixture))
        setup = """SET search_path = pg_temp;
CREATE TEMP TABLE users(id int, customer_id int, home_tenant_id text, guest_suspended_at timestamptz);
CREATE TEMP TABLE customers(id int, status text, tenant_id text, portal_sign_in_enabled bool);
CREATE TEMP TABLE customer_identities(customer_id int, user_id int, tenant_id uuid, status text, guest_key text, guest_blocked bool);
INSERT INTO customers VALUES (1,'active',:'client',true), (2,'active',:'client',true);
INSERT INTO users VALUES (1,NULL,:'tenant',NULL), (2,NULL,:'client',NULL), (3,1,:'client',NULL),
 (4,1,:'client',now()), (5,2,:'client',NULL);
INSERT INTO customer_identities VALUES (2,5,:'client','approved',NULL,false);
CREATE TEMP TABLE audit_events(action text, result text, detail jsonb, created_at timestamptz, target_id uuid);
"""
        def event(client, directory, days):
            detail = json.dumps(dict(clientId=client, tenantId=directory))
            return f"INSERT INTO audit_events VALUES ('staff_membership.confirmed','success','{detail}',now() - interval '{days} days');\n"
        for old in ("0.4.18", "0.4.19", "0.4.20"):
            self.reset()
            self.env.write_text(self.env.read_text().replace(self.old, old))
            before = self.env.read_bytes()
            marker = event(app, tenant, 1).replace("confirmed", "cutover")
            for data in ("", marker, event(app, tenant, 8), event(tenant, tenant, 1), event(app, app, 1),
                         event(app, tenant, -1), "DROP TABLE pg_temp.audit_events;\n"):
                fixture.write_text(setup + data)
                self.trace.write_text("")
                result = subprocess.run(["bash", self.source / "deploy/update.sh"], capture_output=True,
                                        env=environment, text=True, timeout=30)
                self.assertEqual(result.returncode, 42, result.stderr)
                if old != "0.4.18":
                    self.assertIn("1. Guest accounts: 1.", result.stdout)
                    self.assertIn("Outside the partner tenant: 1", result.stdout)
                else:
                    self.assertIn("Install 0.4.20 first", result.stderr)
                host = u.Updater(self.root)
                host.reset()
                with (self.private / "lock").open("a") as lock, patch.dict(os.environ, environment):
                    host.lock_fd = lock.fileno()
                    host.run_script(self.private / "update.sh", tree=self.source)
                self.assertEqual(u.read(host.status)["cause"], "staff_membership")
                self.assertEqual(before, self.env.read_bytes())
                self.assertFalse(self.journal.exists())
                self.assertFalse((self.private / "operation").exists())
                self.assertNotRegex(self.trace.read_text(), "stop -t|pg_dump|--exit-code-from|build --pull")
        # A development build of the cutover version is held too.
        # So is an installation where nobody has signed in yet.
        fixture.write_text(setup + "DELETE FROM pg_temp.users;\n")
        (self.source / "VERSION").write_text("0.4.21-dev.abc1234")
        result = subprocess.run(["bash", self.source / "deploy/update.sh"], capture_output=True, env=environment, text=True, timeout=30)
        self.assertEqual(result.returncode, 42, result.stderr)
        (self.source / "VERSION").write_text("0.4.21")
        fixture.write_text(setup + event(app, tenant, 1))
        self.invoke(PROOF_FIXTURE=str(fixture))
        self.assert_version("0.4.21")

        # A later update may reuse a completed cutover only for the same app and tenant.
        (self.source / "VERSION").write_text("0.4.22")
        original = self.env.read_text()
        fixture.write_text(setup + marker + event(app, tenant, 1))
        # A valid proof for the MSP directory cannot cover a different Partner Center tenant.
        self.env.write_text(original.replace(f"PARTNER_CENTER_TENANT_ID='{tenant}'", f"PARTNER_CENTER_TENANT_ID='{app}'"))
        self.trace.write_text("")
        result = subprocess.run(["bash", self.source / "deploy/update.sh"], capture_output=True,
                                env=environment, text=True, timeout=30)
        self.assertEqual(result.returncode, 42)
        self.assertIn("same partner directory", result.stderr)
        self.assertNotIn(app, result.stderr)
        self.assertNotRegex(self.trace.read_text(), "build --pull|stop -t|pg_dump|--exit-code-from")
        for changed in (app, tenant):
            self.env.write_text(original.replace(changed, "00000000-0000-0000-0000-000000000003"))
            self.trace.write_text("")
            calls = self.invoke(PROOF_FIXTURE=str(fixture), expect=False)
            self.assertNotRegex(calls, "build --pull|stop -t|pg_dump|--exit-code-from")
            self.assert_version("0.4.21")
        self.env.write_text(original)
        fixture.write_text(setup + marker)
        self.invoke(PROOF_FIXTURE=str(fixture))
        self.assert_version("0.4.22")

        # After switching, neither the original marker nor an earlier activation of the same ID counts.
        (self.source / "VERSION").write_text("0.4.23")
        replacement = "00000000-0000-0000-0000-000000000003"
        generation = "00000000-0000-0000-0000-000000000004"
        binding = replacement + "/" + generation
        current = event(replacement, tenant, 1).replace("confirmed", "cutover")
        fixture.write_text(setup + marker + current + f"UPDATE audit_events SET target_id = '{app}' WHERE detail->>'clientId' = '{replacement}';\n")
        for value in (binding, "", "invalid"):
            self.trace.write_text("")
            result = subprocess.run(["bash", self.source / "deploy/update.sh"], capture_output=True,
                                    env=dict(environment, STAFF_BINDING=value), text=True, timeout=30)
            self.assertEqual(result.returncode, 42, result.stderr)
            self.assertNotIn(TOKEN, result.stdout + result.stderr)
            self.assertNotIn("leaked", self.trace.read_text())
            if not value:
                self.assertIn("damaged msp-app.pending.json and no msp-app.json", result.stderr)
                self.assertIn("clear-app AZURE_AD_CLIENT_SECRET", result.stderr)
            self.assertNotRegex(self.trace.read_text(), "build --pull|stop -t|pg_dump|--exit-code-from")
        fixture.write_text(setup + current + f"UPDATE audit_events SET target_id = '{generation}';\n")
        self.invoke(PROOF_FIXTURE=str(fixture), STAFF_BINDING=binding)
        self.assert_version("0.4.23")

    def released_0419_console(self, proof):
        # The installed 0.4.19 script still expects the switch in 0.4.20. A release cannot change that.
        self.cutover_from("0.4.19")
        (self.source / "VERSION").write_text("0.4.20")
        for script in ("updater.py", "update.sh", "update-steps.sh", "lib.sh", "backup.sh", "restore.sh"):
            (self.current / "deploy" / script).write_bytes(tagged_script(self.old, script))
        shutil.copytree(self.current / "deploy", self.private, dirs_exist_ok=True)
        host = driver((self.private / "updater.py").read_bytes())["Updater"](self.root)
        host.reset()
        with (self.private / "lock").open("a") as lock, patch.dict(os.environ, dict(self.environment, PROOF=proof)):
            host.lock_fd = lock.fileno()
            host.run_script(self.private / "update.sh", tree=self.source)
        return u.read(host.status)

    def test_released_0419_console_holds_0420_and_manual_update_does_not(self):
        self.assertEqual(self.released_0419_console("f")["cause"], "staff_membership")
        self.assertNotRegex(self.trace.read_text(), "build --pull|stop -t|pg_dump|--exit-code-from")
        self.assert_version("0.4.19")
        self.trace.write_text("")
        self.assertNotIn("mode=", self.invoke(PROOF="f"))
        self.assert_version("0.4.20")

    def test_released_0419_console_installs_0420_after_the_staff_check(self):
        self.released_0419_console("t")
        self.assertIn("mode=check", self.trace.read_text())
        self.assert_version("0.4.20")

    def cutover_from(self, version):
        self.old = version
        self.copy_release(self.root / "releases" / version, version)
        self.reset()
        (self.source / "VERSION").write_text("0.4.21")

    def test_console_installs_preparation_before_cutover_and_rechecks_at_install(self):
        self.cutover_from("0.4.18")
        for script in ("updater.py", "update.sh", "update-steps.sh", "lib.sh", "backup.sh", "restore.sh"):
            (self.current / "deploy" / script).write_bytes(tagged_script(self.old, script))
        shutil.copytree(self.current / "deploy", self.private, dirs_exist_ok=True)
        preparation = self.root / "preparation"
        self.copy_release(preparation, "0.4.20")
        feed = ReleaseFeed()
        feed.add("0.4.21", "tgz", self.source)
        feed.add("0.4.20", "tar.gz", preparation)

        def install(version, proof, **extra):
            # Reload the scripts installed by the preceding transaction, as systemd would.
            module = driver((self.private / "updater.py").read_bytes())
            host = module["Updater"](self.root)
            host.reset()
            with (self.private / "lock").open("a") as lock, patch.object(module["GitHub"], "get", side_effect=feed.get), \
                    patch.dict(os.environ, dict(self.environment, **extra)):
                host.lock_fd = lock.fileno()
                host.execute(self.check)
                self.assertEqual(host.data["state"], "available", host.data.get("cause"))
                offer = host.data["offer"]
                self.assertEqual(offer["version"], version)
                request = dict(self.check, version=version, releaseId=offer["releaseId"])
                host.execute(dict(request, action="prepare"))
                self.assertEqual(host.data["state"], "prepared", host.data.get("cause"))
                os.environ["PROOF"] = proof
                host.execute(dict(request, action="install"))
            return u.read(host.status)

        self.assertEqual(install("0.4.20", "f")["state"], "complete")
        self.assert_version("0.4.20")
        self.trace.write_text("")
        status = install("0.4.21", "f")
        self.assertEqual(status["cause"], "staff_membership")
        self.assertFalse(status["lastResult"]["rolledBack"])
        self.assertNotRegex(self.trace.read_text(), "build --pull|stop -t|pg_dump|--exit-code-from")
        self.assert_version("0.4.20")
        status = install("0.4.21", "t", DRAIN_PROOF="f")
        self.assertEqual(status["cause"], "staff_membership")
        self.assertFalse(status["lastResult"]["rolledBack"])
        self.assertIn("build --pull", self.trace.read_text())
        self.assertNotRegex(self.trace.read_text(), "--update-ready|stop -t|pg_dump|--exit-code-from")
        self.assert_version("0.4.20")
        status = install("0.4.21", "t", FAIL="migrate")
        self.assertEqual(status["cause"], "migrate")
        self.assertTrue(status["lastResult"]["rolledBack"])
        self.assert_version("0.4.20")
        self.assertEqual(install("0.4.21", "t")["state"], "complete")
        self.assert_version("0.4.21")

    def test_confirmation_expiring_during_build_leaves_previous_release_running(self):
        self.cutover_from("0.4.19")
        calls = self.invoke(PROOF="t", DRAIN_PROOF="f", expect=False)
        self.assertIn("build --pull", calls)
        self.assertNotRegex(calls, "--update-ready|stop -t|pg_dump|--exit-code-from")
        self.assertEqual((self.private / "operation/failure").read_text().strip(), "staff_membership")
        self.assert_version(self.old)

    def test_interrupted_recheck_never_starts_downtime(self):
        self.cutover_from("0.4.19")
        self.invoke(PROOF="t", DRAIN_PROOF="f", CUT="failed", expect=False)
        self.assertEqual(self.journal.read_text().strip(), "failed")
        calls = self.invoke("--resume", PROOF="t", expect=False)
        self.assertEqual((self.private / "operation/failure").read_text().strip(), "staff_membership")
        self.assertNotRegex(calls, "--update-ready|stop -t|pg_dump|--exit-code-from")
        self.assert_version(self.old)

    def test_later_hold_explains_how_to_reload_the_msp_app(self):
        self.cutover_from("0.4.21")
        (self.source / "VERSION").write_text("0.4.22")
        result = subprocess.run(["bash", self.source / "deploy/update.sh"], capture_output=True,
                                env=dict(self.environment, PROOF="f"), text=True, timeout=30)
        self.assertEqual(result.returncode, 42)
        self.assertIn("compose up -d --no-deps web api", result.stderr)
        self.assertNotIn("0.4.20", result.stderr)
        self.assert_version(self.old)

    def test_cutover_resume_rolls_back_before_commit_and_finishes_after_commit(self):
        self.cutover_from("0.4.19")
        self.invoke(PROOF="t", CUT="migrate", expect=False)
        calls = self.invoke("--resume", PROOF="f", expect=False)
        self.assertIn("pg_restore -U", calls)
        self.assertNotIn("--stage-restore", calls)
        self.assert_version("0.4.19")
        self.trace.write_text("")
        self.invoke(PROOF="t", CUT="commit", expect=False)
        calls = self.invoke("--resume", PROOF="f")
        self.assertNotIn("pg_restore -U", calls)
        self.assert_version("0.4.21")

    def test_post_stop_migration_fallback_restores_and_restarts_preparation(self):
        self.cutover_from("0.4.19")
        calls = self.invoke(PROOF="t", FAIL="migrate", expect=False)
        self.assert_version(self.old)
        self.assertLess(calls.index("stop -t"), calls.index("--exit-code-from migrate"))
        self.assertLess(calls.index("--exit-code-from migrate"), calls.index("pg_restore -U"))
        self.assertLess(calls.index("pg_restore -U"), calls.index("restart normal compose"))
        self.assertNotIn("image tag", calls)

    def test_every_precommit_failure(self):
        for phase in ("build", "drain", "stop", "backup", "migrate", "trial", "ready"):
            with self.subTest(phase=phase):
                self.reset()
                calls = self.invoke(FAIL=phase, expect=False)
                self.assert_version(self.old)
                self.assertEqual("pg_restore -U" in calls, phase in ("migrate", "trial", "ready"))
                self.assertEqual("exec -T caddy" in calls, phase not in ("build", "drain"))
                self.assertNotIn("image tag", calls)
                self.assertNotIn("daemon-reload", calls)

    def test_postcommit_failure_recovers_forward(self):
        for phase in ("commit", "start"):
            with self.subTest(phase=phase):
                self.reset()
                self.invoke(FAIL=phase, expect=False)
                self.assertEqual(self.journal.read_text().strip(), phase)
                calls = self.invoke("--resume")
                self.assert_version(VERSION)
                self.assertNotIn("pg_restore -U", calls)

    def test_rollback_failure_resumes_before_reopening(self):
        for phase in ("restore", "restart"):
            with self.subTest(phase=phase):
                self.reset()
                self.invoke(FAIL="trial," + phase, expect=False)
                self.assertEqual(self.journal.read_text().strip(), phase)
                calls = self.invoke("--resume", expect=False)
                self.assert_version(self.old)
                self.assertEqual(calls.count("pg_restore -U"), 1)
                self.assertIn("exec -T caddy", calls)

    def test_power_loss_in_each_phase(self):
        for phase in ("build", "drain", "stop", "backup", "migrate", "trial", "ready",
                      "restore", "restart", "commit", "start", "refresh", "complete", "failed"):
            with self.subTest(phase=phase):
                self.reset()
                self.invoke(CUT=phase, FAIL="trial" if phase in ("restore", "restart", "failed") else "", expect=False)
                self.assertEqual(self.journal.read_text().strip(), phase)
                committed = phase in ("commit", "start", "refresh", "complete")
                calls = self.invoke("--resume", expect=committed)
                self.assert_version(VERSION if committed else self.old)
                self.assertEqual("pg_restore -U" in calls, phase in ("migrate", "trial", "ready", "restore", "restart", "failed"))

    def test_the_earlier_service_recovers_a_manual_upgrade(self):
        # What the 0.2.0 service does at boot: it knows only the earlier names.
        earlier = """import os, pathlib, subprocess, sys
root = pathlib.Path(os.environ["SKYE_INSTALL_ROOT"])
dict(line.split("=", 1) for line in (root / "skye.env").read_text().splitlines())["SKYE_VERSION"]
if sys.argv[1] == "recover":
    subprocess.run(["bash", root / ".updater/operation/update-steps.sh", "resume"], env=dict(os.environ, SKYE_CONSOLE_UPDATE="1"))
    phase = (root / ".updater/journal").read_text().strip()
    assert phase in ("complete", "failed"), phase
    (root / ".updater/journal").unlink()
"""
        for phase in ("build", "drain", "stop", "backup", "migrate", "trial", "ready", "commit", "start", "refresh", "complete"):
            with self.subTest(phase=phase):
                self.reset()
                service = self.private / "updater.py"
                service.write_text(earlier)
                self.invoke(CUT=phase, expect=False)
                (self.root / "update/queue.lock").touch()
                result = subprocess.run([sys.executable, "-I", service, "recover"], env=self.environment, capture_output=True, text=True)
                self.assertEqual(result.returncode, 0, result.stderr)
                committed = phase in ("commit", "start", "refresh", "complete")
                self.assert_version(VERSION if committed else self.old)
                self.assertEqual(service.read_text() == earlier, not committed)

    def test_different_values_for_one_setting_stop_the_update(self):
        with self.env.open("a") as stream:
            stream.write("STYRIMP_TLS='a'\nSKYE_TLS='b'\n")
        calls = self.invoke(expect=False)
        self.assertNotIn("build", calls)
        self.env.write_text(self.env.read_text().replace("SKYE_TLS='b'", "SKYE_TLS='a'"))
        self.invoke()
        self.assert_version(VERSION)

    def test_host_installs_only_prepared_bytes_and_recovers_in_systemd(self):
        for failure, expected, version in (("trial", "failed", self.old), ("", "complete", VERSION)):
            with self.subTest(failure=failure):
                self.reset()
                shutil.copytree(DEPLOY, self.private, dirs_exist_ok=True, ignore=shutil.ignore_patterns("tests"))
                # The candidate installer must not control the running host transaction.
                (self.source / "deploy/update.sh").write_text("exit 91")
                host = u.Updater(self.root)
                host.reset()
                with tarfile.open(host.package, "w:gz") as archive:
                    archive.add(self.source, arcname=NAME)
                item, _ = release(host.package.read_bytes())
                host.data.update(state="prepared", offer=u.candidate(item))
                host.publish()
                requested = dict(id=("a" if failure else "b") * 32, action="install", version=VERSION, releaseId=45)
                self.publish(json.dumps(requested).encode())
                with patch.dict(os.environ, {**self.environment, "CUT": "trial" if failure else "start"}), \
                        patch.object(u, "claim", lambda inbox, private: claim(inbox, private, os.getuid())), \
                        (self.private / "lock").open("a") as lock:
                    with self.assertRaises(u.Failure):
                        host.run("run", lock.fileno())
                    self.assertEqual(u.read(host.status)["state"], "recovery")
                    self.assertFalse(self.request.exists())
                    os.environ.pop("CUT")
                    u.Updater(self.root).run("recover", lock.fileno())
                status = u.read(host.status)
                self.assertEqual(status["state"], expected)
                self.assertEqual(status["lastResult"]["id"], requested["id"])
                self.assertEqual(status["lastResult"]["rolledBack"], bool(failure))
                self.assertEqual(status["installedVersion"], version)
                self.assertEqual(status.get("installedRelease", {}).get("version"), None if failure else VERSION)
                self.assertNotIn(TOKEN, host.status.read_text())
                self.assert_version(version)

    def test_the_service_finishes_the_restore_of_a_console_update(self):
        shutil.copytree(DEPLOY, self.private, dirs_exist_ok=True, ignore=shutil.ignore_patterns("tests"))
        host = u.Updater(self.root)
        host.reset()
        host.data.update(state="installing", pending=dict(id="a" * 32, action="install", version=VERSION, releaseId=45), requestId="a" * 32)
        u.save(host.record, host.data)
        subprocess.run(["bash", str(self.private / "update.sh")], capture_output=True,
                       env=dict(self.environment, FAIL="trial", NO_RENAME="1", STYRIMP_CONSOLE_UPDATE="1", STYRIMP_PREPARED_TREE=str(self.source)))
        restore = self.private / "restore-journal"
        self.assertEqual((self.journal.read_text().split(), restore.read_text().split()), (["restore"], ["swap", "database"]))
        # Standalone recovery would forget the update, so it points to the update instead.
        alone = subprocess.run(["bash", str(self.current / "deploy/restore.sh"), "--recover"], env=self.environment, capture_output=True, text=True)
        self.assertIn("An update needs recovery first", alone.stderr)
        # Through the entry point of the systemd service, not the class.
        result = subprocess.run([sys.executable, "-I", str(self.private / "updater.py"), "recover"], env=self.environment, capture_output=True, text=True)
        self.assertEqual(result.returncode, 0, result.stderr)
        status = u.read(host.status)
        self.assertEqual((status["state"], status["lastResult"]["rolledBack"]), ("failed", True))
        self.assertFalse(restore.exists())
        self.assert_version(self.old)

    def test_missing_or_changed_prepared_archive_never_builds(self):
        host = u.Updater(self.root)
        host.reset()
        item, _ = release(package())
        for data in (None, b"wrong bytes"):
            if data:
                host.package.write_bytes(data)
            host.data.update(state="prepared", offer=u.candidate(item))
            host.execute(dict(id="c"*32, action="install", version=VERSION, releaseId=45))
            self.assertEqual(host.data["cause"], "digest")
            self.assertFalse(self.trace.read_text())

    def test_managed_refresh_failure_never_goes_back(self):
        shutil.copytree(DEPLOY, self.private, dirs_exist_ok=True, ignore=shutil.ignore_patterns("tests"))
        (self.private / "record.json").write_text("{}")
        result = subprocess.run(["bash", str(self.private / "update.sh")], capture_output=True,
                                env=dict(self.environment, NO_SYSTEMD="1", STYRIMP_CONSOLE_UPDATE="1",
                                         STYRIMP_PREPARED_TREE=str(self.source)))
        self.assertNotEqual(result.returncode, 0)
        self.assertEqual(self.journal.read_text().strip(), "refresh")
        calls = self.invoke("--resume")
        self.assert_version(VERSION)
        self.assertNotIn("pg_restore -U", calls)

    def test_rollback_rejects_corrupted_backup(self):
        self.invoke(CUT="restore", FAIL="trial", expect=False)
        next((self.root / "backups").glob("*-db-*")).write_bytes(b"corrupt")
        calls = self.invoke("--resume", expect=False)
        self.assertNotIn("pg_restore -U", calls)
        self.assertEqual(self.journal.read_text().strip(), "restore")

    def test_interrupted_source_change_discards_the_release_and_keeps_the_waiting_time(self):
        shutil.copy(DEPLOY / "updater.py", self.private / "updater.py")
        # The second start of the helper fails, as if the power went out right after the change.
        self.command("python3", f"""
if [[ -e "$SKYE_INSTALL_ROOT/started" ]]; then exit 1; fi
touch "$SKYE_INSTALL_ROOT/started"
exec {sys.executable} "$@"
""")
        script = str(self.source / "deploy/update-source.sh")
        for action, line in (("remove", ""), ("set", "another_token"), ("set another/repo", "")):
            self.reset()
            (self.root / "started").unlink(missing_ok=True)
            host = u.Updater(self.root)
            host.reset()
            retry = int(time.time()) + 1800
            host.data.update(state="prepared", offer={"version": VERSION, "releaseId": 45, "notes": ""}, retry=retry)
            host.package.write_text("archive")
            host.publish()
            result = subprocess.run(["bash", script, *action.split()], env=self.environment, input=line + "\n",
                                    capture_output=True, text=True)
            self.assertNotEqual(result.returncode, 0)
            self.assertEqual(u.settings(self.root)[1], line)
            u.Updater(self.root).run("recover", -1)
            host = u.Updater(self.root)
            self.assertEqual((host.data["state"], host.data["offer"], host.data["retry"]), ("ready", None, retry))
            self.assertFalse(host.package.exists())

    def test_source_script_stdin_and_remove(self):
        script = str(self.source / "deploy/update-source.sh")
        for action, token in (("set", ""), ("set", TOKEN), ("remove", "")):
            args = ["owner/repo"] if action == "set" else []
            result = subprocess.run(["bash", script, action, *args], env=self.environment, input=token + "\n",
                                    capture_output=True, text=True, check=True)
            self.assertNotIn(TOKEN, result.stdout + result.stderr)
            self.assertEqual(u.settings(self.root)[:2], ("owner/repo", token))
            self.assertEqual(self.env.stat().st_mode & 0o777, 0o600)
        before = self.env.read_text()
        self.inbox.mkdir(parents=True, exist_ok=True)
        for waiting in (self.request, self.private / "claimed"):
            waiting.write_text("{}")
            result = subprocess.run(["bash", script, "set"], env=self.environment, input=TOKEN + "\n",
                                    capture_output=True, text=True)
            self.assertNotEqual(result.returncode, 0)
            self.assertIn("is waiting", result.stderr)
            self.assertEqual(self.env.read_text(), before)
            waiting.unlink()


if __name__ == "__main__":
    unittest.main(verbosity=2)
