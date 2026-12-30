#!/usr/bin/env python3
"""Smoke-test SSH credential recovery with a fake installation and Docker CLI."""

import base64
import errno
import json
import os
from pathlib import Path
import pty
import select
import signal
import sys
import tempfile
import termios
import time
import unittest

REPO = Path(__file__).resolve().parents[2]
SCRIPT = REPO / "deploy" / "client-secrets.sh"
KEY = "AZURE_AD_CLIENT_SECRET"
SYNTHETIC_SECRET = 'synthetic-test-only-$(literal)-"quoted"-secret'
VALID_KEY = base64.b64encode(bytes(range(32))).decode("ascii")


class ClientSecretRecoveryTests(unittest.TestCase):
    def setUp(self):
        data = REPO / ".data"
        data.mkdir(exist_ok=True)
        self.temporary = tempfile.TemporaryDirectory(prefix="credential-script-test-", dir=data)
        self.addCleanup(self.temporary.cleanup)
        self.root = Path(self.temporary.name)
        self.install = self.root / "installation"
        self.install.mkdir()
        release = self.install / "releases" / "test"
        (release / "deploy").mkdir(parents=True)
        (release / "deploy" / "docker-compose.yml").write_text("volumes:\n  client_secrets:\n")
        (self.install / "current").symlink_to(release, target_is_directory=True)
        self.write_key(VALID_KEY)
        binary = self.root / "bin"
        binary.mkdir()
        # Simulate the script's root check without escalating or touching the host.
        (binary / "id").write_text("#!/bin/sh\nprintf '0\\n'\n")
        (binary / "id").chmod(0o755)
        self.log = self.root / "docker-calls.jsonl"
        docker = binary / "docker"
        docker.write_text(
            f"#!{sys.executable}\n"
            "import json, os, sys\n"
            "args = sys.argv[1:]\n"
            "body = sys.stdin.read() if 'run' in args and ('replace' in args or 'prepare' in args) else ''\n"
            "with open(os.environ['TEST_DOCKER_LOG'], 'a') as log:\n"
            "    log.write(json.dumps({'args': args, 'stdin': body}) + '\\n')\n"
            "sys.exit(0)\n"
        )
        docker.chmod(0o755)
        self.environment = {
            **os.environ,
            "PATH": f"{binary}:{os.environ['PATH']}",
            "STYRIMP_INSTALL_ROOT": str(self.install),
            "TEST_DOCKER_LOG": str(self.log),
            "TERM": "dumb",
        }

    def write_key(self, value):
        env = self.install / "styrimp.env"
        env.write_text(f"CLIENT_SECRETS_ENCRYPTION_KEY='{value}'\n")
        env.chmod(0o600)

    def run_script(self, arguments, responses=()):
        pid, terminal = pty.fork()
        if pid == 0:
            os.execve("/bin/bash", ["bash", str(SCRIPT), *arguments], self.environment)
        output = bytearray()
        response_index = 0
        deadline = time.monotonic() + 10
        status = None
        try:
            while time.monotonic() < deadline:
                readable, _, _ = select.select([terminal], [], [], 0.1)
                if readable:
                    try:
                        chunk = os.read(terminal, 4096)
                    except OSError as error:
                        if error.errno == errno.EIO:
                            break
                        raise
                    if not chunk:
                        break
                    output.extend(chunk)
                if response_index < len(responses):
                    prompt, answer = responses[response_index]
                    if prompt.encode() in output:
                        # Send only after bash's silent read has disabled terminal echo.
                        if not termios.tcgetattr(terminal)[3] & termios.ECHO:
                            os.write(terminal, answer.encode() + b"\n")
                            response_index += 1
            else:
                self.fail("Recovery script did not finish within 10 seconds.")
            _, status = os.waitpid(pid, 0)
        finally:
            os.close(terminal)
            if status is None:
                try:
                    os.kill(pid, signal.SIGKILL)
                    os.waitpid(pid, 0)
                except ProcessLookupError:
                    pass
        calls = [json.loads(line) for line in self.log.read_text().splitlines()] if self.log.exists() else []
        return os.waitstatus_to_exitcode(status), output.decode("utf8", errors="replace"), calls

    def container_calls(self, calls):
        return [call for call in calls if "run" in call["args"]]

    def assert_secret_not_exposed(self, output, calls):
        self.assertNotIn(SYNTHETIC_SECRET, output, "The terminal exposed the synthetic secret.")
        self.assertTrue(all(SYNTHETIC_SECRET not in arg for call in calls for arg in call["args"]), "A secret was passed in Docker arguments.")

    def test_replace_sends_secret_only_over_stdin(self):
        code, output, calls = self.run_script(
            ["replace", KEY, "--expires-at", "2030-01-31T23:59:59Z", "--reason", "Restore sign-in"],
            [("New client secret: ", SYNTHETIC_SECRET), ("Repeat client secret: ", SYNTHETIC_SECRET)],
        )
        self.assertEqual(code, 0, output)
        self.assert_secret_not_exposed(output, calls)
        containers = self.container_calls(calls)
        self.assertEqual(len(containers), 1)
        self.assertEqual(containers[0]["stdin"], SYNTHETIC_SECRET)
        args = containers[0]["args"]
        self.assertEqual(args[args.index("run"):], ["run", "--rm", "--no-deps", "-T", "api", "--client-secrets", "replace", KEY, "--expires-at", "2030-01-31T23:59:59Z", "--reason", "Restore sign-in"])
        self.assertEqual(args[args.index("--env-file") + 1], str(self.install / "styrimp.env"))

    def test_customer_app_id_is_forwarded_and_secret_stays_on_stdin(self):
        app = "10000000-0000-0000-0000-000000000001"
        code, output, calls = self.run_script(
            ["replace", "CUSTOMER_PORTAL_CLIENT_SECRET", "--client-id", app, "--expires-at", "2030-01-31T23:59:59Z", "--reason", "Recovery"],
            [("New client secret: ", SYNTHETIC_SECRET), ("Repeat client secret: ", SYNTHETIC_SECRET)])
        self.assertEqual(code, 0, output)
        self.assert_secret_not_exposed(output, calls)
        call, = self.container_calls(calls)
        self.assertEqual(call["stdin"], SYNTHETIC_SECRET)
        self.assertEqual(call["args"][call["args"].index("--client-id") + 1], app)

    def test_app_preparation_is_silent_and_msp_switch_needs_a_trial(self):
        code, output, calls = self.run_script(["switch", KEY, "--reason", "Test"])
        self.assertNotEqual(code, 0)
        self.assertIn("trial sign-in", output)
        self.assertEqual(calls, [])
        code, output, calls = self.run_script(
            ["prepare", "PARTNER_CENTER_CLIENT_SECRET", "--client-id", "10000000-0000-0000-0000-000000000001",
             "--expires-at", "2030-01-31T23:59:59Z", "--reason", "Prepare app"],
            [("New client secret: ", SYNTHETIC_SECRET), ("Repeat client secret: ", SYNTHETIC_SECRET)])
        self.assertEqual(code, 0, output)
        self.assert_secret_not_exposed(output, calls)
        call, = self.container_calls(calls)
        self.assertIn("prepare", call["args"])
        self.assertEqual(call["stdin"], SYNTHETIC_SECRET)

    def test_msp_emergency_switch_requires_revision_and_warns(self):
        revision = "10000000-0000-0000-0000-000000000001"
        for key in ("CUSTOMER_PORTAL_CLIENT_SECRET", "PARTNER_CENTER_CLIENT_SECRET", KEY):
            code, _, calls = self.run_script(["force-switch", key, "--reason", "Recovery"])
            self.assertNotEqual(code, 0)
            self.assertEqual(calls, [])
        code, output, calls = self.run_script(["force-switch", KEY, "--revision", revision, "--reason", "Recovery"])
        self.assertEqual(code, 0, output)
        self.assertIn("without trial or automatic return", output)
        call, = self.container_calls(calls)
        self.assertIn("force-switch", call["args"])
        self.assertIn(revision, call["args"])

    def test_clear_app_forwards_only_a_replaceable_key_without_prompting(self):
        for key in ("all", "apps", "INVALID"):
            code, _, calls = self.run_script(["clear-app", key, "--reason", "Recovery"])
            self.assertNotEqual(code, 0)
            self.assertEqual(calls, [])
        key = "CUSTOMER_PORTAL_CLIENT_SECRET"
        code, output, calls = self.run_script(["clear-app", key, "--reason", "Recovery"])
        self.assertEqual(code, 0, output)
        self.assertNotIn("New client secret:", output)
        call, = self.container_calls(calls)
        self.assertEqual(call["args"][-5:], ["--client-secrets", "clear-app", key, "--reason", "Recovery"])
        self.assertEqual(call["stdin"], "")

    def test_clear_all_forwards_recovery_reason_without_prompting(self):
        code, output, calls = self.run_script(["clear", "all", "--reason", "Recover corrupted encrypted store"])
        self.assertEqual(code, 0, output)
        self.assertNotIn("New client secret:", output)
        self.assert_secret_not_exposed(output, calls)
        containers = self.container_calls(calls)
        self.assertEqual(len(containers), 1)
        self.assertEqual(containers[0]["stdin"], "")
        args = containers[0]["args"]
        self.assertEqual(args[args.index("run"):], ["run", "--rm", "--no-deps", "-T", "api", "--client-secrets", "clear", "all", "--reason", "Recover corrupted encrypted store"])

    def test_invalid_configuration_rejects_before_docker(self):
        self.write_key("invalid-encryption-key")
        code, output, calls = self.run_script(["clear", "all", "--reason", "Test invalid configuration"])
        self.assertNotEqual(code, 0)
        self.assertIn("32-byte key", output)
        self.assertEqual(calls, [], "Invalid configuration invoked Docker.")

    def test_missing_expiry_and_invalid_reasons_reject_before_docker(self):
        cases = [
            ["replace", KEY, "--reason", "Restore sign-in"],
            ["replace", KEY, "--expires-at", "2030-01-31T23:59:59Z"],
            ["clear", "all", "--reason", ""],
            ["clear", "all", "--reason", "one\ntwo"],
            ["clear", "all", "--reason", "x" * 501],
            ["replace", "UNSUPPORTED_SECRET", "--expires-at", "2030-01-31T23:59:59Z", "--reason", "Invalid credential"],
        ]
        for arguments in cases:
            with self.subTest(arguments=arguments[:2]):
                code, output, calls = self.run_script(arguments)
                self.assertNotEqual(code, 0)
                self.assertNotIn("New client secret:", output)
                self.assertEqual(calls, [], "Invalid input invoked Docker.")

    def test_mismatched_confirmation_never_starts_a_container(self):
        code, output, calls = self.run_script(
            ["replace", KEY, "--expires-at", "2030-01-31T23:59:59Z", "--reason", "Restore sign-in"],
            [("New client secret: ", SYNTHETIC_SECRET), ("Repeat client secret: ", "different-test-value")],
        )
        self.assertNotEqual(code, 0)
        self.assertIn("do not match", output)
        self.assert_secret_not_exposed(output, calls)
        self.assertNotIn("different-test-value", output)
        self.assertEqual(self.container_calls(calls), [])


if __name__ == "__main__":
    unittest.main(verbosity=2)
