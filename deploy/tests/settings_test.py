#!/usr/bin/python3
"""Exercise the host exchange and Compose wrapper in a disposable tree, without Docker."""
import copy
from datetime import datetime, timezone
import fcntl
import json
import os
from pathlib import Path
import shutil
import stat
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
import uuid

DEPLOY = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(DEPLOY))
import settings
import backups
import questions

ORIGINAL = dict(customerHostname="", externalHostname="", deviceChanges=False, backgroundJobs=True)
TARGET = dict(customerHostname="", externalHostname="proxy.example.test", deviceChanges=True, backgroundJobs=False)


class PowerLoss(BaseException):
    pass


class Tests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.private = self.root / ".updater"
        self.private.mkdir()
        (self.root / "release").mkdir()
        (self.root / "current").symlink_to("release")
        self.exchange = self.root / "update"
        self.exchange.mkdir()
        self.exchange.chmod(0o2750)
        self.inbox = self.exchange / "inbox"
        self.inbox.mkdir(mode=0o700)
        self.inbox.chmod(0o2700)
        self.req = self.inbox / "settings.json"
        self.work = self.exchange / "work.lock"
        self.work.touch()
        self.lock = (self.private / "lock").open("a")
        self.addCleanup(self.lock.close)
        fcntl.flock(self.lock, fcntl.LOCK_EX)
        self.env = self.root / "skye.env"
        self.env.write_text("SKYE_HOSTNAME='console.example.test'\nUPDATE_GITHUB_TOKEN='protected-fixture'\n"
                            "SKYE_TLS='internal'\n")
        settings.Installer(self.root).publish()
        self.host = settings.Settings(self.root)
        self.host.publish(None)
        self.calls = []
        self.failure = []
        self.prepare(TARGET)
        self.addCleanup(patch.stopall)
        self.resolve = patch.object(settings, "resolves", return_value=True).start()
        patch.object(settings.time, "sleep", return_value=None).start()

    def status(self):
        return json.loads(self.host.result.read_bytes())

    def prepare(self, values):
        current = self.host.read()[0]
        self.item = dict(requestId=str(uuid.uuid4()), revision=self.status()["revision"], expected=current,
                         values=values, confirmDeviceChanges=values["deviceChanges"] and not current["deviceChanges"])
        self.publish(json.dumps(self.item).encode())

    def publish(self, data):
        self.req.write_bytes(data)
        self.req.chmod(0o600)

    def invoke(self, action):
        self.calls.append(action)
        with self.work.open() as file, self.assertRaises(BlockingIOError):
            fcntl.flock(file, fcntl.LOCK_EX | fcntl.LOCK_NB)
        if self.failure and self.failure[0] == action:
            self.failure.pop(0)
            raise subprocess.CalledProcessError(1, action)

    def process(self, stop=None):
        def step(phase):
            if phase == stop:
                raise PowerLoss()
        worker = settings.Settings(self.root, step)
        worker.invoke = self.invoke
        worker.run(self.lock.fileno(), os.getuid())

    def check(self, state, expected):
        self.assertEqual(self.status()["lastResult"], dict(requestId=self.item["requestId"], state=state))
        self.assertEqual(self.host.read()[0], expected)
        self.assertEqual(self.status()["externalHostname"], expected["externalHostname"])
        self.assertEqual(json.loads((self.exchange / "certificate-host.json").read_bytes())["externalHostname"],
                         expected["externalHostname"])
        self.assertFalse(any(f.exists() for f in (self.host.journal, self.host.claimed, self.host.busy, self.host.recovery)))
        self.assertFalse(self.req.exists())
        self.assertIn("UPDATE_GITHUB_TOKEN='protected-fixture'", self.env.read_text())
        self.assertNotIn("protected-fixture", self.host.result.read_text())
        self.assertEqual(stat.S_IMODE(self.host.result.stat().st_mode), 0o640)

    def test_guided_defaults_match_general_settings(self):
        answers = {questions.HOST: "console.example.test"}
        for key in settings.FIELDS.values():
            self.assertTrue(questions.use_default(key, answers, None))
            self.assertFalse(questions.use_default(key, {}, None, advanced=True))
        self.env.write_text("".join(f"{key}='{value}'\n" for key, value in answers.items()))
        self.assertEqual(self.host.read(), (ORIGINAL, answers[questions.HOST]))
        self.host.publish(None)
        self.assertEqual(self.status()["externalHostname"], "")
        self.assertEqual(self.status()["customerHostname"], "")

    def test_customer_name_checks_and_recovery(self):
        target = dict(ORIGINAL, customerHostname="portal.example.test")
        for name in ("console.example.test", TARGET["externalHostname"]):
            self.prepare(dict(TARGET, customerHostname=name))
            self.process()
            self.check("changed", ORIGINAL)
        self.prepare(target)
        self.resolve.return_value = False
        self.process()
        self.check("customerDns", ORIGINAL)
        self.assertEqual(self.calls, [])
        self.resolve.return_value = True
        self.prepare(target)
        with patch.object(settings.Installer, "active", return_value="legacy"):
            self.process()
        self.check("certificate", ORIGINAL)
        self.assertEqual(self.calls, [])
        self.prepare(target)
        with patch.object(settings.Installer, "internal_digest", side_effect=OSError()):
            self.process()
        self.check("restored", ORIGINAL)
        self.prepare(target)
        with patch.object(settings.Installer, "internal_digest", return_value="verified"):
            self.process()
        self.check("applied", target)
        self.assertEqual(self.calls[-2:], ["drain", "caddy"])
        self.assertEqual(self.status()["customerHostname"], target["customerHostname"])
        host = json.loads((self.exchange / "certificate-host.json").read_bytes())
        self.assertEqual(host["customerHostname"], target["customerHostname"])
        self.assertEqual(host["externalHostname"], "")
        # A broken customer listener must not block going back, or removing the name.
        with patch.object(settings.Installer, "internal_digest", side_effect=OSError()):
            self.prepare(ORIGINAL)
            self.failure = ["caddy"]
            self.process()
            self.check("restored", target)
            self.prepare(ORIGINAL)
            self.process()
        self.check("applied", ORIGINAL)
        self.assertEqual(self.status()["customerHostname"], "")

    def test_external_name_needs_no_local_dns_or_certificate(self):
        self.resolve.return_value = False
        with patch.object(settings.Installer, "active", return_value="legacy"):
            with patch.object(settings.Installer, "saved", return_value="a" * 64):
                self.process()
        self.check("applied", TARGET)

    def test_customer_name_ignores_the_proxy_name_in_the_certificate(self):
        self.process()
        target = dict(TARGET, customerHostname="portal.example.test")
        self.prepare(target)
        asked = []
        def served(cert, name):
            if name == TARGET["externalHostname"] or name in broken:
                raise OSError()
            return "a" * 64
        broken = []
        with patch.object(settings.Installer, "active", return_value="legacy"), \
                patch.object(settings.Installer, "saved", return_value="a" * 64), \
                patch.object(settings.Installer, "files", return_value=(self.env, self.env)), \
                patch.object(settings.Installer, "served", served), \
                patch.object(settings, "missing_name", side_effect=lambda leaf, names: asked.extend(names)):
            self.process()
            self.check("applied", target)
            # Changing only the external name does not depend on the customer listener.
            broken.append("portal.example.test")
            for name in ("", TARGET["externalHostname"]):
                values = dict(target, externalHostname=name)
                self.prepare(values)
                self.process()
                self.check("applied", values)
            # A new customer name that is not served is still rolled back.
            broken.append("other.example.test")
            self.prepare(dict(target, customerHostname="other.example.test"))
            self.process()
            self.check("restored", target)
        self.assertEqual(asked, ["console.example.test", "portal.example.test", "console.example.test", "other.example.test"])

    def test_unmanaged_certificates_keep_working_without_a_customer_name(self):
        (self.exchange / "certificate-host.json").unlink()
        text = self.env.read_text()
        for line in ("SKYE_CERT_DIR='/etc/custom-certs'\n", "SKYE_TLS='/certs/custom.crt /certs/custom.key'\n"):
            self.env.write_text(text.replace("SKYE_TLS='internal'\n", "") + line)
            for values in (TARGET, ORIGINAL):
                self.prepare(values)
                self.process()
                self.assertEqual(self.status()["lastResult"]["state"], "applied")
                self.assertFalse(self.host.busy.exists())
            self.prepare(dict(ORIGINAL, customerHostname="portal.example.test"))
            self.process()
            self.assertEqual(self.status()["lastResult"]["state"], "certificate")
            self.assertFalse(self.host.busy.exists() or self.host.journal.exists())

    def test_customer_proxy_paths(self):
        import re
        from urllib.parse import unquote
        config = (DEPLOY / "Caddyfile").read_text()
        pattern = re.search(r"path_regexp restricted `([^`]+)`", config)[1]
        for path in ["/msp", "/msp.rsc", "/MSP/", "//mSp//settings", "/ad%6din", "/api//admin/customers",
                     "/api/v1/%41dmin/", "/api/v1/%2561dmin", "/api%2fv1%2Fadmin", "/api/v1/platform-certificate",
                     "/api/v1/integration", "/api/v1/admin/general", "/api/v1/ADMIN", "/%6dsp%2f"]:
            self.assertRegex(unquote(path), pattern)
        for path in ["/", "/login", "/legal", "/third-party-licenses.txt", "/_next/static/file.js",
                     "/api/auth/callback/azure-ad", "/api/customer-auth/callback/customer", "/api/v1/customers/id/modules"]:
            self.assertNotRegex(path, pattern)

    def test_exact_schema_and_limits(self):
        base = json.dumps(self.item).encode()
        bad = [b"", b"{", b'{"revision":"bad",' + base[1:], base + b" " * 4096,
               json.dumps(dict(self.item, confirmDeviceChanges=False)).encode()]
        for field in ("LICENSES_PROVIDER_WRITES_ENABLED", "licenses", "SKYE_TLS", "path", "command"):
            for key in ("expected", "values", None):
                item = copy.deepcopy(self.item)
                (item[key] if key else item)[field] = True
                bad.append(json.dumps(item).encode())
        for field in self.item:
            item = self.item.copy()
            del item[field]
            bad.append(json.dumps(item).encode())
        for value in ("example", "https://proxy.example.test", "a..test", "-host.test", "127.0.0.1",
                      "a" * 64 + ".test", "*.example.test", "x.test\nOTHER='1'", "x.test:443", 1, None):
            bad.append(json.dumps(dict(self.item, values=dict(TARGET, externalHostname=value))).encode())
        for field in ("deviceChanges", "backgroundJobs"):
            for value in (1, 0, "true", None):
                bad.append(json.dumps(dict(self.item, values=dict(TARGET, **{field: value}))).encode())
        bad.append(json.dumps(dict(self.item, requestId="../outside")).encode())
        before = self.env.read_bytes()
        for data in bad:
            self.publish(data)
            self.process()
            self.assertFalse(self.req.exists())
            self.assertEqual(before, self.env.read_bytes())
        self.assertEqual(self.calls, [])

    def test_untrusted_files(self):
        target = self.root / "untouched"
        self.req.rename(target)
        data = target.read_bytes()
        for case in ("link", "dangling", "hardlink", "fifo", "mode", "directory"):
            if case == "link":
                self.req.symlink_to(target)
            elif case == "dangling":
                self.req.symlink_to(self.root / "absent")
            elif case == "hardlink":
                os.link(target, self.req)
            elif case == "fifo":
                os.mkfifo(self.req)
            elif case == "directory":
                self.req.mkdir()
                (self.req / "target").symlink_to(target)
            else:
                self.publish(data)
                self.req.chmod(0o640)
            self.process()
            self.assertFalse(os.path.lexists(self.req))
            self.assertEqual(target.read_bytes(), data)
        self.assertEqual(self.calls, [])

    def test_only_changed_settings_use_new_keys(self):
        with self.env.open("a") as stream:
            stream.write("SKYE_EXTERNAL_HOSTNAME=''\n")
        self.process()
        self.check("applied", TARGET)
        self.assertIn("STYRIMP_EXTERNAL_HOSTNAME='proxy.example.test'", self.env.read_text())
        self.assertNotIn("SKYE_EXTERNAL_HOSTNAME=", self.env.read_text())
        self.assertIn("SKYE_HOSTNAME=", self.env.read_text())

    def test_only_affected_services_and_replay_after_intervening_changes(self):
        replay = self.req.read_bytes()
        for values, command in ((TARGET, "both"), (dict(TARGET, externalHostname=""), "caddy"),
                                (dict(ORIGINAL, backgroundJobs=False), "api"), (ORIGINAL, "api")):
            self.prepare(values)
            self.process()
            self.check("applied", values)
            self.assertEqual(self.calls[-2:], ["drain", command])
            self.assertEqual(stat.S_IMODE(self.env.stat().st_mode), 0o600)
        self.publish(replay)
        self.process()
        self.check("applied", ORIGINAL)
        self.assertEqual(len(self.calls), 8)

    def test_drain_rechecks_work_and_refuses_competing_operations(self):
        for other in ("certificate.json", "request.json"):
            (self.inbox / other).touch()
            self.prepare(TARGET)
            self.process()
            self.check("busy", ORIGINAL)
            (self.inbox / other).unlink()
        with self.work.open() as f:
            fcntl.flock(f, fcntl.LOCK_SH)
            self.prepare(TARGET)
            self.process()
            self.check("busy", ORIGINAL)
        self.assertFalse(self.calls)
        self.failure = ["drain"]
        self.prepare(TARGET)
        self.process()
        self.check("busy", ORIGINAL)
        self.assertEqual(self.calls, ["drain"])
        self.prepare(TARGET)
        self.host.write(dict(ORIGINAL, backgroundJobs=False))
        self.process()
        self.check("changed", dict(ORIGINAL, backgroundJobs=False))

    def test_repeated_readiness_failure_keeps_recovery_guard(self):
        self.failure = ["both", "both"]
        with self.assertRaises(subprocess.CalledProcessError):
            self.process()
        for path in (self.host.journal, self.host.busy, self.host.recovery):
            self.assertTrue(path.exists())
            self.assertEqual(stat.S_IMODE(path.stat().st_mode), 0o600)
            self.assertNotIn("protected-fixture", path.read_text())
        self.process()
        self.check("restored", ORIGINAL)
        self.assertEqual(self.calls, ["drain", "both", "both", "both"])

    def test_interruption_at_every_boundary(self):
        for phase in ("busy", "claim", "drain", "journal", "staged", "env", "ready", "host", "restore",
                      "restore-env", "restore-ready", "restore-host", "result"):
            with self.subTest(phase=phase):
                self.prepare(TARGET)
                self.failure = ["both"] if phase.startswith("restore") else []
                with self.assertRaises(PowerLoss):
                    self.process(phase)
                self.assertTrue(self.host.busy.exists())
                self.process()
                if phase in ("busy", "claim", "drain", "result"):
                    self.check("applied", TARGET)
                    self.prepare(ORIGINAL)
                    self.process()
                else:
                    self.check("restored", ORIGINAL)

    def test_private_stage_is_exclusive_and_cleaned_after_failure_or_reboot(self):
        before = self.env.read_bytes()
        owner = self.env.stat().st_uid, self.env.stat().st_gid
        self.host.temp.symlink_to(self.env)
        with self.assertRaises(FileExistsError):
            self.host.write(TARGET)
        self.assertEqual(self.env.read_bytes(), before)
        self.assertFalse(os.path.lexists(self.host.temp))
        with patch.object(settings.os, "replace", side_effect=OSError):
            with self.assertRaises(OSError):
                self.host.write(TARGET)
        self.assertFalse(self.host.temp.exists())
        self.host.temp.write_bytes(before)
        self.process()
        self.assertEqual(owner, (self.env.stat().st_uid, self.env.stat().st_gid))
        self.assertFalse(self.host.temp.exists())
        self.check("applied", TARGET)

    def test_upgrade_refresh_installs_units_preserves_timer_and_publishes_actual_host(self):
        (self.root / "current/deploy").symlink_to(DEPLOY)
        (self.private / "units-installed").touch()
        self.req.unlink()
        self.host.write(TARGET)
        self.host.temp.write_bytes(b"partial")
        script = """
set -eu
. "$1"
systemctl() { echo "$*"; [[ "$1" != is-enabled ]]; }
install() {
    if [[ "${!#}" = /etc/systemd/system/* ]]; then echo "unit ${!#}"; return; fi
    [[ "${!#}" = "$SKYE_INSTALL_ROOT/"* ]] || exit 1
    /usr/bin/install "$@"
}
mkdir -p "$SKYE_INSTALL_ROOT/bin"
for command in systemctl install; do
    { echo '#!/usr/bin/env bash'; declare -f "$command"; echo "$command" ' "$@"'; } > "$SKYE_INSTALL_ROOT/bin/$command"
    chmod 700 "$SKYE_INSTALL_ROOT/bin/$command"
done
export PATH="$SKYE_INSTALL_ROOT/bin:$PATH"
install_updater
"""
        completed = subprocess.run(["bash", "-c", script, "test", str(DEPLOY / "lib.sh")], check=True,
                                   env=dict(os.environ, SKYE_INSTALL_ROOT=str(self.root), STYRIMP_CONSOLE_UPDATE="1"),
                                   text=True, capture_output=True)
        self.assertIn("enable --now styrimp-settings.timer", completed.stdout)
        self.assertIn("unit /etc/systemd/system/styrimp-settings.timer", completed.stdout)
        self.assertTrue((self.private / "backups.py").exists())
        self.assertFalse(json.loads((self.exchange / "backup-result.json").read_bytes())["values"]["enabled"])
        self.assertIn("enable styrimp-settings.service", completed.stdout)
        self.assertIn("enable --now styrimp-settings.path", completed.stdout)
        self.assertNotIn("enable --now styrimp-updater.timer", completed.stdout)
        self.assertNotIn("restart styrimp-updater.timer", completed.stdout)
        self.assertFalse(json.loads((self.exchange / "checks.json").read_bytes())["enabled"])
        self.assertIn(f"PathExists={self.req}", (self.private / "styrimp-settings.path").read_text())
        self.assertIn(f"DOCKER_CONFIG={self.private}/docker", (self.private / "styrimp-settings.service").read_text())
        for name in ("settings.py", "settings-apply.sh"):
            self.assertEqual(stat.S_IMODE((self.private / name).stat().st_mode), 0o700)
        self.assertFalse(self.host.temp.exists())
        self.assertEqual(self.status()["externalHostname"], TARGET["externalHostname"])
        self.assertNotEqual(self.status()["revision"], self.item["revision"])

    def test_real_driver_uses_lib_and_only_fixed_service_names(self):
        for name in ("settings-apply.sh", "lib.sh"):
            shutil.copyfile(DEPLOY / name, self.private / name)
        for command, script in (("id", "echo 0"), ("docker", """
test -z "${STYRIMP_CUSTOMER_HOSTNAME+x}${SKYE_EXTERNAL_HOSTNAME+x}${DEVICES_PROVIDER_WRITES_ENABLED+x}${BACKGROUND_JOBS_ENABLED+x}"
echo "$*" >> "$SKYE_INSTALL_ROOT/calls"
""")):
            binary = self.root / command
            binary.write_text("#!/bin/sh\nset -e\n" + script)
            binary.chmod(0o700)
        with patch.dict(os.environ, PATH=f"{self.root}:{os.environ['PATH']}", SKYE_INSTALL_ROOT=str(self.root),
                        SKYE_EXTERNAL_HOSTNAME="wrong.example.test", STYRIMP_CUSTOMER_HOSTNAME="wrong.example.test",
                        DEVICES_PROVIDER_WRITES_ENABLED="false",
                        BACKGROUND_JOBS_ENABLED="true"):
            self.host.run(self.lock.fileno(), os.getuid())
        self.check("applied", TARGET)
        calls = (self.root / "calls").read_text()
        self.assertIn("run --rm --no-deps -T api --update-ready", calls)
        self.assertNotIn("update-trial", calls)
        self.assertIn("--no-deps --no-build --force-recreate -t 300 api caddy", calls)
        self.assertIn("http://api:8080/health/ready", calls)
        self.assertIn("http://web:3000/login", calls)
        self.assertNotIn("protected-fixture", calls)



class BackupTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.inbox = self.root / "update/inbox"
        self.inbox.mkdir(mode=0o700, parents=True)
        self.private = self.root / ".updater"
        self.private.mkdir()
        self.host = backups.Backups(self.root)
        self.host.publish()
        self.file = self.inbox / "backup.json"
        self.values = dict(enabled=True, time="02:30", keep=2)
        self.item = dict(requestId=str(uuid.uuid4()), revision=self.host.state["revision"], values=self.values)
        self.lock = (self.private / "lock").open("a")
        self.addCleanup(self.lock.close)
        fcntl.flock(self.lock, fcntl.LOCK_EX)

    def publish(self, data):
        self.file.write_bytes(data)
        self.file.chmod(0o600)

    def run_host(self, stop=None):
        def step(phase):
            if phase == stop:
                raise PowerLoss()
        worker = backups.Backups(self.root, step)
        worker.invoke = self.invoke
        worker.run(self.lock.fileno(), os.getuid())
        return worker.state

    def invoke(self, fd, stamp):
        self.assertEqual(self.lock.fileno(), fd)
        with (self.private / "lock").open("a") as other, self.assertRaises(BlockingIOError):
            fcntl.flock(other, fcntl.LOCK_EX | fcntl.LOCK_NB)
        self.make_set(stamp)

    def make_set(self, stamp):
        for path in self.host.files(stamp):
            self.assertFalse(os.path.lexists(path))
            path.write_bytes(b"synthetic backup")
            path.chmod(0o600)
        backups.Backups(self.root).finalize(stamp)

    def test_retention_spans_both_prefixes_in_timestamp_order(self):
        stamp = "20250102-000000"
        paths = self.host.files(stamp, "skye")
        for path in paths:
            path.write_bytes(b"old")
            path.chmod(0o600)
        backups.save(self.host.marker(stamp), [backups.identity(path) for path in paths])
        self.assertTrue(self.host.collision(stamp))
        self.host.state["values"]["keep"] = 2
        self.host.publish()
        self.make_set("20250101-000000")
        self.assertEqual([k for k, row in self.host.inventory() if row["verified"]],
                         [(stamp, "skye"), ("20250101-000000", "styrimp")])
        self.make_set("20250103-000000")
        self.assertTrue(all(path.exists() for path in paths))
        self.make_set("20250104-000000")
        self.assertFalse(any(path.exists() for path in paths))
        # Checksums leave together with their set and never count as one.
        sums = self.host.checksums("20250103-000000")
        sums.write_text("synthetic")
        self.make_set("20250105-000000")
        self.assertFalse(sums.exists())

    def test_strict_settings_and_untrusted_claims(self):
        valid = json.dumps(self.item).encode()
        self.assertEqual(backups.parse(valid), self.item)
        for bad in (dict(keep=True), dict(keep=0), dict(keep=91), dict(keep=4.5), dict(time="24:00"),
                    dict(time="02:00;exit"), dict(time="2:00"), dict(enabled=1), dict(path="/tmp")):
            with self.assertRaises(ValueError):
                backups.parse(json.dumps(dict(self.item, values={**self.values, **bad})).encode())
        for data in (valid.replace(b'"keep":', b'"keep":2,"keep":'), b"[]", b"{}", valid + b"{}",
                     json.dumps(dict(self.item, command="backup")).encode(), b"x" * 4097):
            self.publish(data)
            self.assertIsNone(self.run_host()["lastResult"])
            self.assertFalse(self.file.exists())
        target = self.root / "unrelated"
        target.write_bytes(valid)
        target.chmod(0o600)
        for attack in ("symlink", "link", "fifo"):
            if attack == "symlink":
                self.file.symlink_to(target)
            elif attack == "link":
                os.link(target, self.file)
            else:
                os.mkfifo(self.file)
            self.assertIsNone(self.run_host()["lastResult"])
            self.assertEqual(target.read_bytes(), valid)
            self.assertFalse(os.path.lexists(self.file))

    def test_dst_spring_gap_and_fall_overlap(self):
        def due(at, last=None):
            return backups.due(datetime.fromisoformat(at).replace(tzinfo=timezone.utc), self.values, last)
        self.assertFalse(due("2026-03-29T00:59"))
        self.assertTrue(due("2026-03-29T01:00"))
        self.assertFalse(due("2026-10-25T00:29"))
        self.assertTrue(due("2026-10-25T00:30"))
        self.assertFalse(due("2026-10-25T01:30", "2026-10-25"))
        self.assertTrue(due("2026-10-26T01:30", "2026-10-25"))

    def test_schedule_and_manual_share_retention_without_touching_unknown_files(self):
        self.publish(json.dumps(self.item).encode())
        status = self.run_host()
        self.assertEqual(status["lastResult"]["state"], "saved")
        self.assertEqual(status["values"], self.values)
        self.host.result.unlink()
        self.assertEqual(self.run_host()["values"], self.values)
        self.publish(json.dumps(self.item).encode())
        self.assertEqual(self.run_host()["revision"], status["revision"])
        folder = self.host.folder
        other = folder / "skye-db-unrelated.dump"
        other.write_bytes(b"keep")
        link = folder / "skye-db-20240101-000000.dump"
        link.symlink_to(other)
        for i in range(1, 4):
            self.make_set(f"2025010{i}-000000")
        self.assertFalse(self.host.files("20250101-000000")[0].exists())
        altered = self.host.files("20250102-000000")[1]
        altered.write_bytes(b"unrelated")
        self.make_set("20250104-000000")
        self.make_set("20250105-000000")
        self.assertTrue(link.is_symlink())
        self.assertEqual(other.read_bytes(), b"keep")
        self.assertEqual(altered.read_bytes(), b"unrelated")
        self.assertFalse(self.host.files("20250103-000000")[0].exists())
        self.assertEqual([r["verified"] for _, r in self.host.inventory()], [True, True, False])
        self.assertNotIn(str(self.root), self.host.result.read_text())

    def test_settings_and_manual_recovery_never_repeat_an_uncertain_backup(self):
        self.publish(json.dumps(self.item).encode())
        with self.assertRaises(PowerLoss):
            self.run_host("journal")
        state = self.run_host()
        self.assertEqual(state["values"], self.values)
        self.assertEqual(state["lastResult"]["state"], "saved")
        for boundary, expected in (("journal", "interrupted"), ("backup", "verified"), ("result", "verified")):
            with self.subTest(boundary=boundary):
                self.publish(json.dumps(dict(requestId=str(uuid.uuid4()), revision=state["revision"], values=None)).encode())
                with self.assertRaises(PowerLoss):
                    self.run_host(boundary)
                with patch.object(self, "invoke", side_effect=AssertionError("replayed")):
                    state = self.run_host()
                self.assertEqual(state["lastRun"]["state"], expected)
                self.assertFalse(self.host.journal.exists())
                self.assertFalse(self.host.busy.exists())
                for marker in self.private.glob("verified-*"):
                    marker.unlink()
                for path in self.host.folder.iterdir():
                    path.unlink()

    def test_schedule_is_off_by_default_runs_once_and_refuses_low_space_or_other_work(self):
        state = self.run_host()
        self.assertIsNone(state["lastRun"])
        self.assertFalse(state["values"]["enabled"])
        for name in ("request.json", "certificate.json", "settings.json", None):
            if name:
                (self.inbox / name).touch()
            self.publish(json.dumps(dict(requestId=str(uuid.uuid4()), revision=state["revision"], values=None)).encode())
            with patch.object(backups.shutil, "disk_usage") as disk:
                disk.return_value.free = 1
                state = self.run_host()
                self.assertEqual(state["lastRun"]["state"], "busy" if name else "space")
            if name:
                (self.inbox / name).unlink()
        self.assertEqual(list(self.host.folder.iterdir()), [])
        state["values"].update(enabled=True, time="00:00")
        backups.save(self.host.record, state)
        result, = self.run_host()["scheduled"]
        self.assertEqual(result["state"], "verified")
        self.assertEqual(self.run_host()["scheduled"], [result])

    def test_other_host_work_only_delays_the_scheduled_backup(self):
        self.host.state["values"].update(enabled=True, time="00:00")
        self.host.publish()
        for folder, name in ((self.inbox, "request.json"), (self.host.exchange, "certificate-busy")):
            (folder / name).touch()
            self.assertEqual(self.run_host()["scheduled"], [])
            self.assertFalse(self.host.journal.exists())
            (folder / name).unlink()
        self.assertEqual([r["state"] for r in self.run_host()["scheduled"]], ["verified"])

    def test_a_corrected_time_still_runs_today_and_a_past_time_starts_tomorrow(self):
        def at(hour, minute, day=5):
            with patch.object(backups, "datetime", wraps=datetime) as clock:
                clock.now.return_value = datetime(2026, 1, day, hour - 1, minute, tzinfo=timezone.utc)
                return self.run_host()
        def save(state, time, hour, minute):
            values = dict(self.values, time=time)
            self.publish(json.dumps(dict(requestId=str(uuid.uuid4()), revision=state["revision"], values=values)).encode())
            return at(hour, minute)
        state = save(self.host.state, "08:00", 10, 0)
        self.assertEqual(at(10, 1)["scheduled"], [])
        save(state, "11:00", 10, 5)
        self.assertEqual(at(10, 59)["scheduled"], [])
        state = at(11, 0)
        self.assertEqual(len(state["scheduled"]), 1)
        # A completed run stays the only one of its day.
        save(state, "12:00", 11, 5)
        self.assertEqual(len(at(12, 0)["scheduled"]), 1)
        self.assertEqual(len(at(12, 0, 6)["scheduled"]), 2)

    def test_outage_retains_scheduled_receipts_and_recovery_does_not_duplicate_them(self):
        self.host.state["values"].update(enabled=True, time="00:00")
        for day in range(1, 4):
            now = datetime(2026, 1, day, 4, tzinfo=timezone.utc)
            with patch.object(backups, "datetime", wraps=datetime) as clock:
                clock.now.return_value = now
                if day == 1:
                    self.host.publish()
                with self.assertRaises(PowerLoss):
                    self.run_host("result")
                state = self.run_host()
                self.assertEqual(len(state["scheduled"]), day)
                self.assertEqual(state["scheduled"][-1], state["lastRun"])
                self.assertEqual(state["lastRun"]["state"], "verified")

    def test_backup_directory_must_be_real(self):
        self.host.folder.rmdir()
        self.host.folder.symlink_to(self.private)
        with self.assertRaises(ValueError):
            backups.Backups(self.root)


if __name__ == "__main__":
    unittest.main()
