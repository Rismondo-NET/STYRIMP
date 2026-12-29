#!/usr/bin/env python3
"""Exercise the actual installer, OpenSSL and a local TLS socket without Docker or systemd."""
import importlib.util
import json
import os
from pathlib import Path
import socket
import ssl
import stat
import subprocess
import tempfile
import threading
import unittest
from unittest.mock import patch
import uuid

DEPLOY = Path(__file__).resolve().parents[1]
spec = importlib.util.spec_from_file_location("certificate", DEPLOY / "certificate.py")
cert = importlib.util.module_from_spec(spec)
spec.loader.exec_module(cert)
NAME = "console.example.test"
EXTERNAL = "access.example.test"


def material(folder, algorithm="ec", days=30, usage="digitalSignature", purpose="serverAuth", names=None):
    key = folder / "test.key"
    algo = ["ec", "-pkeyopt", "ec_paramgen_curve:prime256v1"] if algorithm == "ec" else [algorithm]
    chain = cert.openssl("req", "-new", "-x509", "-nodes", "-newkey", *algo, "-days", str(days),
                         "-subj", "/CN=" + NAME, "-addext", "keyUsage=" + usage,
                         "-addext", "extendedKeyUsage=" + purpose,
                         "-addext", "subjectAltName=" + (names or "DNS:" + NAME + ",DNS:" + EXTERNAL),
                         "-keyout", str(key))
    return dict(chain=chain.decode(), key=key.read_text(), fingerprint=cert.fingerprint(chain),
                expectedFingerprint="a" * 64, requestId=str(uuid.uuid4()), deploymentId=str(uuid.uuid4()))


class PowerLoss(BaseException):
    pass


class Console(cert.Installer):
    def __init__(self, root, stop=None):
        def step(name):
            if name == stop:
                raise PowerLoss()
        super().__init__(root, step)
        self.live = self.saved(self.active()) or "a" * 64
        self.reject_new = False
        self.reject_old = False

    def reload(self):
        slot = self.active()
        self.live = self.saved(slot) or "a" * 64
        if self.reject_new and slot == "a" or self.reject_old and slot == "internal":
            self.live = "f" * 64

    def internal_digest(self):
        if self.live != "a" * 64:
            raise OSError()
        return self.live

    def served(self, name):
        return self.live


class CertificateTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.certs = self.root / "certs"
        self.certs.mkdir()
        self.private = self.root / ".updater"
        self.private.mkdir()
        self.inbox = self.root / "update/inbox"
        self.inbox.mkdir(parents=True, mode=0o700)
        # As prepare_exchange creates it: below a setgid folder, so with setgid itself.
        self.inbox.chmod(0o2700)
        self.request = self.inbox / "certificate.json"
        self.env = self.root / "skye.env"
        self.env.write_text(f"SKYE_TLS='internal'\nSKYE_HOSTNAME='{NAME}'\nSKYE_EXTERNAL_HOSTNAME='{EXTERNAL}'\n")
        self.item = material(self.root)
        self.sleep = patch.object(cert.time, "sleep", return_value=None)
        self.sleep.start()
        self.addCleanup(self.sleep.stop)

    def publish(self, data):
        self.request.write_bytes(data)
        self.request.chmod(0o600)

    def test_strict_claim_and_discard_even_for_malicious_files(self):
        data = json.dumps(self.item).encode()
        target = self.root / "untouched"
        target.write_bytes(data)
        target.chmod(0o600)
        for attack in ("symlink", "dangling", "hardlink", "fifo", "directory", "oversize", "mode", "json",
                       "duplicate", "extra", "type", "fingerprint", "uuid"):
            with self.subTest(attack=attack):
                if attack == "symlink":
                    self.request.symlink_to(target)
                elif attack == "dangling":
                    self.request.symlink_to(self.root / "absent")
                elif attack == "hardlink":
                    os.link(target, self.request)
                elif attack == "fifo":
                    os.mkfifo(self.request)
                elif attack == "directory":
                    self.request.mkdir()
                    (self.request / "link").symlink_to(target)
                elif attack == "oversize":
                    self.publish(data + b" " * cert.LIMIT)
                elif attack == "mode":
                    self.publish(data)
                    self.request.chmod(0o644)
                elif attack == "json":
                    self.publish(b"{")
                elif attack == "duplicate":
                    self.publish(b'{"key":"invalid",' + data[1:])
                else:
                    change = {"extra": dict(path="/invalid"), "type": dict(chain=[]),
                              "uuid": dict(deploymentId="invalid"), "fingerprint": dict(fingerprint="A" * 64)}
                    self.publish(json.dumps(dict(self.item, **change[attack])).encode())
                with self.assertRaises(ValueError):
                    cert.claim(self.inbox, self.private, os.getuid())
                self.assertEqual(target.read_bytes(), data)
                self.assertEqual(list(self.inbox.iterdir()), [])
                self.assertEqual(list(self.private.iterdir()), [])
        self.publish(data)
        self.assertEqual(cert.claim(self.inbox, self.private, os.getuid()), self.item)
        self.assertFalse(self.request.exists())

    def test_validation_is_independent_of_api(self):
        def check(item):
            cert.validate(item["chain"].encode(), item["key"].encode(), [NAME, EXTERNAL], item["fingerprint"])
        check(self.item)
        check(material(self.root, "rsa:2048"))
        other = material(self.root)
        for invalid in [dict(self.item, key=other["key"]), dict(self.item, chain=self.item["chain"] + other["chain"]),
                        dict(self.item, fingerprint="b" * 64), dict(self.item, chain=self.item["chain"] + "extra"),
                        dict(self.item, key=self.item["key"] * 2), material(self.root, "rsa:1024"),
                        material(self.root, days=1), material(self.root, usage="keyEncipherment"),
                        material(self.root, purpose="clientAuth"), material(self.root, names="DNS:" + NAME)]:
            with self.assertRaises((ValueError, subprocess.CalledProcessError)):
                check(invalid)

    def test_customer_name_requires_a_matching_san(self):
        with self.env.open("a") as stream:
            stream.write("STYRIMP_CUSTOMER_HOSTNAME='customers.example.test'\n")
        host = Console(self.root)
        self.assertEqual(host.names, [NAME, EXTERNAL, "customers.example.test"])
        self.assertEqual(cert.missing_name(self.item["chain"].encode(), host.names), host.customer)
        wildcard = material(self.root, names="DNS:*.example.test")
        self.assertIsNone(cert.missing_name(wildcard["chain"].encode(), host.names))
        self.assertEqual(cert.missing_name(wildcard["chain"].encode(), ["x.y.example.test"]), "x.y.example.test")
        with patch.object(cert, "openssl", return_value=b"DNS:*.test"):
            self.assertEqual(cert.missing_name(b"", ["foo.test"]), "foo.test")

    def test_tls_probe_connects_with_sni(self):
        chain = self.root / "leaf.pem"
        chain.write_text(self.item["chain"])
        ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        ctx.load_cert_chain(chain, self.root / "test.key")
        names = []
        ctx.set_servername_callback(lambda sock, name, ctx: names.append(name))
        with socket.socket() as server:
            server.settimeout(4)
            server.bind(("127.0.0.1", 0))
            server.listen()
            def accept():
                with server.accept()[0] as client, ctx.wrap_socket(client, server_side=True):
                    pass
            for authority in (None, self.item["chain"]):
                worker = threading.Thread(target=accept)
                worker.start()
                self.assertEqual(cert.probe(NAME, server.getsockname()[1], authority), self.item["fingerprint"])
                worker.join(timeout=5)
            self.assertEqual(names, [NAME, NAME])

    def test_install_from_internal_then_rotate_and_remove_previous_key(self):
        console = Console(self.root)
        console.publish()
        instance = json.loads((console.exchange / "certificate-host.json").read_bytes())["instanceId"]
        with patch.object(cert, "claim", side_effect=lambda i, p: original(i, p, os.getuid())):
            self.publish(json.dumps(self.item).encode())
            console.run()
            self.assertFalse(self.request.exists())
            self.assertEqual(console.live, self.item["fingerprint"])
            self.assertEqual(console.active(), "a")
            self.assertEqual(stat.S_IMODE((self.certs / "a.key").stat().st_mode), 0o600)
            self.assertIn("/certs/a.key", self.env.read_text())
            self.assertFalse(console.journal.exists())
            self.assertFalse(console.busy.exists())
            second = material(self.root)
            second["expectedFingerprint"] = console.live
            self.publish(json.dumps(second).encode())
            console.run()
            self.assertEqual(console.live, second["fingerprint"])
            self.assertEqual(console.active(), "b")
            self.assertFalse((self.certs / "a.key").exists())
            self.assertEqual(json.loads((console.exchange / "certificate-host.json").read_bytes())["instanceId"], instance)
            self.assertEqual(json.loads(console.result.read_bytes())["state"], "installed")
            for path in [console.result, console.exchange / "certificate-host.json", self.env]:
                self.assertNotIn("PRIVATE KEY", path.read_text())

    def test_manual_cli_and_legacy_pair_use_the_same_switch(self):
        console = Console(self.root)
        staged = self.private / "manual-certificate"
        staged.mkdir()
        (staged / "tls.crt").write_text(self.item["chain"])
        (staged / "tls.key").write_text(self.item["key"])
        console.publish()
        console.manual("pem")
        self.assertIn("STYRIMP_TLS=", self.env.read_text())
        self.assertNotIn("SKYE_TLS=", self.env.read_text())
        self.assertIn("SKYE_HOSTNAME=", self.env.read_text())
        self.assertEqual(console.live, self.item["fingerprint"])
        self.assertEqual(console.active(), "a")
        console.manual("internal")
        self.assertEqual(console.active(), "internal")
        self.assertFalse((self.certs / "a.key").exists())
        self.assertFalse(console.result.exists())

        console.selector.unlink()
        self.env.write_text(self.env.read_text().replace("internal", cert.DIRECTIVES["legacy"]))
        (self.certs / "tls.crt").write_text(self.item["chain"])
        (self.certs / "tls.key").write_text(self.item["key"])
        console = Console(self.root)
        self.assertEqual(console.active(), "legacy")
        next_item = material(self.root)
        next_item["expectedFingerprint"] = console.live
        self.assertEqual(console.install(next_item), "installed")
        self.assertFalse((self.certs / "tls.key").exists())
        self.assertEqual(console.live, next_item["fingerprint"])

    def test_interrupted_publication_and_rejected_material_leave_no_handover(self):
        console = Console(self.root)
        (self.inbox / "certificate.tmp").write_text("interrupted")
        self.publish(json.dumps(dict(self.item, key="invalid")).encode())
        with patch.object(cert, "claim", side_effect=lambda i, p: original(i, p, os.getuid())):
            console.run()
        self.assertEqual(list(self.inbox.iterdir()), [])
        self.assertFalse(console.busy.exists())
        self.assertFalse(console.journal.exists())
        self.assertEqual(json.loads(console.result.read_bytes())["code"], "WRITE_FAILED")
        self.assertEqual(console.active(), "internal")

    def internal(self, expected):
        return dict(requestId=str(uuid.uuid4()), deploymentId=str(uuid.uuid4()), expectedFingerprint=expected, mode="internal")

    def test_internal_requires_exact_mode_and_confirms_authority_before_retiring_old_pair(self):
        console = Console(self.root)
        self.assertEqual(console.install(self.item), "installed")
        request = self.internal(console.live)
        for change in (dict(mode=True), dict(mode="legacy"), dict(key=""), dict(chain="internal"), dict(fingerprint="a"*64)):
            with self.assertRaises(ValueError):
                cert.parse(json.dumps({**request, **change}).encode())
        console.reject_old = True
        self.assertEqual(console.install(cert.parse(json.dumps(request).encode())), "restored")
        self.assertTrue((self.certs / "a.key").exists())
        self.assertEqual(console.live, self.item["fingerprint"])
        console.reject_old = False
        with patch.object(cert, "claim", side_effect=lambda i, p: original(i, p, os.getuid())):
            self.publish(json.dumps(self.internal(console.live)).encode())
            console.run()
        self.assertFalse((self.certs / "a.key").exists())
        self.assertEqual(json.loads(console.result.read_bytes())["fingerprint"], "a" * 64)
        self.assertIsNone(json.loads((console.exchange / "certificate-host.json").read_bytes())["savedFingerprint"])

    def test_internal_power_loss_never_accepts_the_old_listener_as_internal(self):
        for stop in ("journal", "checked", "selector", "reload", "confirmed", "result", "retire"):
            with self.subTest(stop=stop):
                console = Console(self.root)
                if console.active() == "internal":
                    self.item.update(requestId=str(uuid.uuid4()))
                    self.assertEqual(console.install(self.item), "installed")
                worker = Console(self.root, stop)
                with self.assertRaises(PowerLoss):
                    worker.install(cert.parse(json.dumps(self.internal(console.live)).encode()))
                reboot = Console(self.root)
                if stop == "selector":
                    reboot.live = self.item["fingerprint"]
                reboot.recover()
                result = json.loads(reboot.result.read_bytes())
                installed = stop in ("reload", "confirmed", "result", "retire")
                self.assertEqual(result["state"], "installed" if installed else "restored")
                self.assertEqual(reboot.active(), "internal" if installed else "a")
                self.assertFalse(reboot.journal.exists())

    def test_changed_fingerprint_is_never_overwritten(self):
        console = Console(self.root)
        console.live = "b" * 64
        self.assertEqual(console.install(self.item), "failed")
        self.assertEqual(console.live, "b" * 64)
        self.assertEqual(console.active(), "internal")

    def test_listener_failure_rolls_back_and_checks_the_old_leaf(self):
        for broken in (False, True):
            console = Console(self.root)
            console.reject_new = True
            console.reject_old = broken
            state = console.install(self.item)
            self.assertEqual(console.active(), "internal")
            self.assertEqual(state, "failed" if broken else "restored")
            self.assertEqual(json.loads(console.result.read_bytes())["code"],
                             "RESTORE_FAILED" if broken else "LISTENER_CHECK_FAILED")

    def test_power_loss_at_every_boundary_keeps_a_complete_pair_and_settles(self):
        for stop in ("journal", "validated", "certificate", "key", "checked", "selector", "environment",
                     "reload", "confirmed", "result", "retire", "restore", "reload-old"):
            with self.subTest(stop=stop):
                console = Console(self.root, stop)
                previous = console.live
                self.item.update(requestId=str(uuid.uuid4()), expectedFingerprint=previous)
                console.reject_new = stop in ("restore", "reload-old")
                with self.assertRaises(PowerLoss):
                    console.install(self.item)
                # A restart reads the selector, not the pre-crash process.
                restarted = Console(self.root)
                restarted.recover()
                result = json.loads(restarted.result.read_bytes())
                installed = stop in ("selector", "environment", "reload", "confirmed", "result", "retire")
                self.assertEqual(result["state"], "installed" if installed else "restored")
                self.assertEqual(restarted.live, self.item["fingerprint"] if installed else previous)
                self.assertFalse(restarted.journal.exists())
                self.assertFalse(restarted.busy.exists())
                self.assertFalse(list(self.certs.glob("*.new")))
                # Each boundary starts with an independent internal listener.
                restarted.switch("internal")
                for path in self.certs.glob("a.*"):
                    path.unlink()


original = cert.claim
if __name__ == "__main__":
    unittest.main()
