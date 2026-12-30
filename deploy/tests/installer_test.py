#!/usr/bin/env python3
"""Exercise real entry points in disposable directories with guest commands stubbed."""
import fcntl
import hashlib
import json
import os
from pathlib import Path
import pty
import select
import shutil
import signal
import subprocess
import sys
import tempfile
import termios
import time
import unittest
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))
from installer_fixture import simulate

DEPLOY = Path(__file__).resolve().parents[1]
TENANT = "10000000-0000-0000-0000-000000000001"
CLIENT = "10000000-0000-0000-0000-000000000002"
PARTNER = "10000000-0000-0000-0000-000000000003"
SECRET = "fixture_hidden_value"
GUIDED = ["console.example.test", "internal", TENANT, CLIENT, SECRET, PARTNER, SECRET]
AUTO = ["--config", "answers", "--non-interactive"]
ADVANCED = ["--advanced"]
PORTAL = "10000000-0000-0000-0000-000000000004"
KEY = "A" * 43 + "="
QUESTIONS = ["console.example.test", "outside.example.test", "", "internal",
             TENANT, CLIENT, SECRET, "02.03.2031", PARTNER, SECRET, "03.04.2031",
             "", "false", "Example/Portal", SECRET, KEY, PORTAL, SECRET, "04.05.2031"]
# Choose non-standard ports by number in the advanced summary.
FIRST = QUESTIONS + ["2", "7443", "3", "8080"]
# Secrets and their dates are never saved.
REPEAT = [value if value in (SECRET, KEY) or value[2:3] == "." else "" for value in QUESTIONS]


class Installer(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.base = Path(temp.name)
        self.root = self.base / "guest"
        self.setup = self.base / "setup"
        self.env = self.root / "styrimp.env"
        self.private = self.root / ".updater"
        self.source = self.base / "source"
        self.units = self.base / "units"
        self.units.mkdir()
        shutil.copytree(DEPLOY, self.source / "deploy", ignore=shutil.ignore_patterns("tests", "__pycache__"))
        template = "platform-frontend/lib/client-secrets/manifest-template.json"
        (self.source / template).parent.mkdir(parents=True)
        shutil.copy(DEPLOY.parent / template, self.source / template)
        (self.source / "VERSION").write_text("0.1.1")
        simulate(self.source, self.units)
        with (self.source / "deploy/images.py").open("a") as script:
            script.write(f"\nTEMP_ROOT = Path({str(self.base)!r})\nRUNNING = TEMP_ROOT / \"images-running\"\n")
        (self.base / "answers").write_text(f"""STYRIMP_HOSTNAME=console.example.test
AZURE_AD_TENANT_ID={TENANT}
AZURE_AD_CLIENT_ID={CLIENT}
AZURE_AD_CLIENT_SECRET={SECRET}
PARTNER_CENTER_CLIENT_ID={PARTNER}
PARTNER_CENTER_CLIENT_SECRET={SECRET}
UPDATE_GITHUB_TOKEN={SECRET}
""")
        self.bin = self.base / "bin"
        self.bin.mkdir()
        self.stub("id", 'if [[ $BLOCK == *root* ]]; then echo 1; else echo 0; fi')
        self.stub("ip", "echo 1: eth0 inet 192.0.2.1/24 inet 127.0.0.1/8 inet6 ::1/128")
        self.stub("ss", """echo 'users:(("fixture-proxy",pid=123,fd=6))'""")
        self.stub("hostname", "echo guest.example.test")
        self.stub("systemd-detect-virt", '[[ $BLOCK == *container* ]] && echo lxc')
        self.stub("systemctl", '[[ $BLOCK != *systemd* ]]')
        self.stub("openssl", '[[ $BLOCK != *openssl* ]] && exec /usr/bin/openssl "$@"')
        self.stub("containerd", """echo 'root = "/data/images"'""")
        self.stub("sync", 'echo "sync $*" >> "$CALLS"')
        self.stub("sleep", "exit 0")
        self.stub("install", '''
if [[ ${!#} == /etc/systemd/system/* ]]; then cp "${@: -2:1}" "$UNITS/$(basename "${!#}")"; exit; fi
[[ ${!#} == "$STYRIMP_INSTALL_ROOT/"* ]] || exit 1
if [[ "$*" == *"-g 1654"* ]]; then mkdir -p "${!#}"; chmod 700 "${!#}"; exit; fi
exec /usr/bin/install "$@"
''')
        self.stub("docker", '''
echo "$*" >> "$CALLS"
case "$*" in
 "context show") echo default ;;
 "info") [[ $BLOCK != *engine* ]] ;;
 *"DriverStatus"*) if [[ $BLOCK == store ]]; then echo io.containerd.snapshotter.v1; fi ;;
 *"HTTPProxy"*) if [[ $BLOCK == *proxy* ]]; then echo configured; fi ;;
 "info -f "*) echo /var/lib/docker ;;
 "compose version") [[ $BLOCK != *compose* ]] ;;
 *"build --pull")
 if [[ $BLOCK == delayed ]]; then
   trap 'touch "$CALLS.signal"; /bin/sleep 0.6; touch "$CALLS.done"; exit 130' TERM
   touch "$CALLS.started"
   while true; do /bin/sleep 0.1; done
 fi
 if [[ ,$BLOCK, == *,build,* ]]; then echo "no space left fixture_hidden_value"; exit 2; fi ;;
 *"up -d"*) if [[ $BLOCK == failedstart ]]; then echo "migration failed"; exit 1; fi; if [[ $BLOCK == start ]]; then kill -INT "$PPID"; exit 130; fi ;;
 *"logs "*) echo "error token fixture_hidden_value"; cat "$STYRIMP_INSTALL_ROOT/styrimp.env" ;;
 compose*"ps -a "*) echo running ;;
 *"exec -T caddy wget "*) [[ $BLOCK != stopped ]] ;;
 *"run --rm --no-deps -T api --client-secrets staff-binding --activated-at")
   case "$BLOCK" in
     pending) exit 1 ;;
     unreadable) echo fixture_hidden_value ;;
     *) echo installation ;;
   esac ;;
 *"run --rm --no-deps -T api --client-secrets active-replacement "*)
   case "$BLOCK ${!#}" in
     *msp-active*" AZURE_AD_CLIENT_SECRET"|*partner-active*" PARTNER_CENTER_CLIENT_SECRET") echo active ;;
     *unreadable*) echo fixture_hidden_value ;;
     *) exit 1 ;;
   esac ;;
 *"exec -T postgres psql "*)
   query=$(cat)
   [[ $query == *"BEGIN READ ONLY"* && $query == *"staff_membership.confirmed"* ]] || exit 1
   case "$BLOCK" in
     nostatus) echo fixture_hidden_value; exit 1 ;;
     malformedstatus) echo fixture_hidden_value ;;
     staff) echo "2026-01-02|" ;;
     partneronly) echo "|2026-01-03" ;;
     connected|stopped|pending|unreadable) echo "2026-01-02|2026-01-03" ;;
     *) echo "|" ;;
   esac ;;
 *"volume ls"*) if [[ $BLOCK == foreign || $BLOCK == stuck || ( $BLOCK == scoped && ! -f $CALLS.removed ) ]]; then echo styrimp_pgdata; echo unrelated; fi ;;
 "image inspect -f"*) [[ $BLOCK != pruned ]] ;;
 "volume rm styrimp_pgdata") touch "$CALLS.removed" ;;
 *"volume inspect"*) if [[ $BLOCK == scoped || $BLOCK == stuck ]]; then echo styrimp/pgdata; fi ;;
esac
''')
        self.calls = self.base / "calls"
        self.prompts = self.base / "prompts"

    def stub(self, name, body):
        path = self.bin / name
        path.write_text("#!/bin/bash\nset -eu\n" + body)
        path.chmod(0o700)

    def environment(self, block="", root=None):
        return dict(PATH=f"{self.bin}:/usr/bin:/bin", STYRIMP_INSTALL_ROOT=str(self.root if root is None else root),
                   BLOCK=block, UNITS=str(self.units), CALLS=str(self.calls), PROMPTS=str(self.prompts), COLUMNS="80")

    def invoke(self, op="install", args=(), lines=(), ok=True, block="", root=None):
        result = subprocess.run(["bash", self.source / "deploy" / (op + ".sh"), *args], env=self.environment(block, root),
                                cwd=self.base, input="".join(line + "\n" for line in lines), text=True,
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=20)
        for value in (SECRET, KEY, "corrected_secret"):
            self.assertNotIn(value, result.stdout)
        self.assertEqual(result.returncode == 0, ok, result.stdout)
        return result.stdout

    def draft(self):
        path, = self.setup.glob("*.json")
        self.assertEqual(self.setup.stat().st_mode & 0o777, 0o700)
        self.assertEqual(path.stat().st_mode & 0o777, 0o600)
        self.assertEqual(path.stat().st_uid, os.geteuid())
        for file in self.setup.iterdir():
            for value in (SECRET, KEY, "test-password"):
                self.assertNotIn(value, file.read_text())
        return path

    def test_prepare(self):
        self.invoke(args=["--check"])
        self.assertFalse(self.setup.exists())
        for extra in (["--check"], ["--non-interactive"], ["--config", "answers"]):
            self.invoke(args=["--prepare", *extra], ok=False)
        self.invoke(args=["--prepare"], block="root", ok=False)
        self.assertFalse(self.setup.exists())
        out = self.invoke(args=["--prepare"], lines=["https://wrong", "old.example.test", "", ""])
        self.assertIn("full DNS name", out)
        for label in ("Guest administrator", "login.microsoftonline.com", "STYRIMP - MSP",
                      "STYRIMP - Partner Center", "STYRIMP - Customer Portal (required for customer sign-in)",
                      "v2 access tokens with acct and amr", "Guests cannot sign in", "HTTPS redirect URI",
                      "docs/APP-MSP.md", "docs/APP-PARTNER-CENTER.md", "docs/APP-CUSTOMER-PORTAL.md",
                      "tenant ID", "client ID", "secret Value", "Secret ID", "expiry date"):
            self.assertIn(label, out)
        self.assertNotIn("Certificate mode", out)
        self.assertNotIn("HTTP port (", out)
        self.assertNotIn(":443/", out)
        updated = self.invoke(args=["--prepare", "--advanced"],
                              lines=["", FIRST[0], FIRST[0], FIRST[1], "", "2", "8443", "7443", ""])
        self.assertIn("Enter for old.example.test", updated)
        self.assertIn("Port 8443 is unavailable", updated)
        self.assertIn("Use different names", updated)
        sheet = updated.split("App registrations —")[-1]
        self.assertNotIn("old.example.test", sheet)
        for path in ("/api/auth/callback/azure-ad", "/api/customer-auth/callback/customer"):
            self.assertIn("https://old.example.test" + path, out)
            self.assertIn("https://console.example.test:7443" + path, sheet)
            self.assertIn("https://outside.example.test" + path, sheet)
        self.assertNotIn("token ", self.calls.read_text())
        out = self.invoke(lines=["", *GUIDED[1:], "cancel"])
        self.assertNotIn("Console DNS name (", out)
        self.assertNotIn("HTTPS port (", out)
        self.assertIn("External DNS name  outside.example.test", out)
        self.assertIn("Console https://console.example.test:7443", out)
        self.assertFalse(list(self.setup.iterdir()))
        self.assertFalse(self.root.exists())

    def test_manifest_rejects_bad_addresses_and_ids(self):
        sys.path.insert(0, str(DEPLOY))
        self.addCleanup(sys.path.remove, str(DEPLOY))
        import questions as q
        answers = {q.HOST: "console.example.com", q.HTTPS: "443"}
        for key in (q.CLIENT, q.PORTAL):
            for value in ("invalid", "00000000-0000-0000-0000-000000000000"):
                with self.assertRaisesRegex(q.Problem, "complete GUID"):
                    q.build_manifest(key, value, answers)
        for key, value in ((q.HOST, "https://console.example.com"), (q.CUSTOMER, "*.example.com"),
                           (q.EXTERNAL, "Console.example.com"), (q.EXTERNAL, "access.123"), (q.HTTPS, "65536")):
            with self.assertRaisesRegex(q.Problem, "DNS names and HTTPS port"):
                q.build_manifest(q.PORTAL, PORTAL, {**answers, key: value})
        long = ".".join(["a" * 56] * 4)
        with self.assertRaisesRegex(q.Problem, "256 characters"):
            q.build_manifest(q.PORTAL, PORTAL, {**answers, q.EXTERNAL: long})

    def test_host_name_fits_a_sign_in_address(self):
        sys.path.insert(0, str(DEPLOY))
        self.addCleanup(sys.path.remove, str(DEPLOY))
        import questions as q
        room = 256 - len("https://:65535" + q.CUSTOMER_CALLBACK)
        name = ".".join(["a" * 60] * 3 + ["b" * (room - 183)])
        for key in (q.HOST, q.EXTERNAL):
            self.assertIsNone(q.validate(key, name, {}))
            self.assertIn("too long for a Microsoft sign-in address", q.validate(key, name + "b", {}))

    def test_prepare_manifests(self):
        out = self.invoke(args=["--prepare"], lines=["console.example.com", "1", "invalid", CLIENT, "2", CLIENT.upper(), PORTAL, "1", PORTAL, PARTNER, "2", CLIENT, PARTNER, "", ""])
        self.assertEqual(out.count("belongs to another STYRIMP app"), 4)
        self.assertIn("Do not paste a manifest again", out)
        self.assertIn("existing or shared app would drop its other settings", out)
        self.assertIn("complete GUID with hyphens", out)
        self.assertNotIn("token ", self.calls.read_text())
        blocks = [json.JSONDecoder().raw_decode("{" + body)[0] for body in out.split("\n{")[1:]]
        self.assertEqual([app["appId"] for app in blocks], [CLIENT, CLIENT, PORTAL, PORTAL, PARTNER, PARTNER])
        for app in (CLIENT, PORTAL):
            self.assertNotIn(app, self.draft().read_text())

    def test_prepare_refuses_saved_client_ids(self):
        self.invoke(args=["--prepare"], lines=["console.example.com", ""])
        data = json.loads(self.draft().read_text())
        data.pop("checksum")
        data["answers"].update(AZURE_AD_CLIENT_ID=CLIENT, PARTNER_CENTER_CLIENT_ID=PARTNER)
        data["checksum"] = hashlib.sha256(json.dumps(data, sort_keys=True).encode()).hexdigest()
        self.draft().write_text(json.dumps(data, sort_keys=True))
        out = self.invoke(args=["--prepare"], lines=["", "", "2", CLIENT, PARTNER, "", "1", PORTAL, "2", CLIENT, "", "1", CLIENT, "", ""])
        self.assertEqual(out.count("belongs to another STYRIMP app"), 3)
        self.assertEqual(out.count("Setup already saved this app"), 1)
        self.assertNotIn("AzureADMultipleOrgs", out)

    def interrupt_questions(self, lines, prompt, sig, shown=1, args=()):
        with subprocess.Popen(["bash", self.source / "deploy/install.sh", *args], cwd=self.base, env=self.environment(),
                              stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT) as child:
            try:
                child.stdin.write("".join(line + "\n" for line in lines).encode())
                child.stdin.flush()
                output = b""
                while not output.endswith(prompt.encode()) or output.count(prompt.encode()) < shown:
                    self.assertTrue(select.select([child.stdout], [], [], 5)[0], output)
                    chunk = os.read(child.stdout.fileno(), 8192)
                    self.assertTrue(chunk, output)
                    output += chunk
                before = self.draft().read_bytes()
                if sig:
                    child.send_signal(sig)
                output += child.communicate(timeout=5)[0]
                self.assertEqual(child.returncode, -sig if sig in (signal.SIGKILL, signal.SIGHUP) else 130, output)
                self.assertNotIn(SECRET.encode(), output)
                self.assertNotIn(KEY.encode(), output)
                self.assertEqual(self.draft().read_bytes(), before)
                self.assertFalse(self.root.exists())
                return json.loads(before)["answers"]
            finally:
                if child.poll() is None:
                    child.kill()

    def test_question_interruptions(self):
        for sig in (signal.SIGINT, signal.SIGTERM, signal.SIGHUP, signal.SIGKILL, None):
            for count, prompt, key, expected in (
                (1, "External DNS name (optional): ", "STYRIMP_HOSTNAME", FIRST[0]),
                (9, "Partner Center secret (required): ", "PARTNER_CENTER_CLIENT_ID", PARTNER),
                (18, "Customer Portal expiry (optional): ", "CUSTOMER_PORTAL_CLIENT_ID", PORTAL),
                (len(FIRST), "an item number to edit it, or cancel: ", "CUSTOMER_PORTAL_CLIENT_ID", PORTAL),
            ):
                with self.subTest(signal=sig, prompt=prompt):
                    answers = self.interrupt_questions(FIRST[:count], prompt, sig, 3 if count == len(FIRST) else 1, ADVANCED)
                    self.assertEqual(answers[key], expected)
                    self.assertFalse(any(k.endswith(("_SECRET", "_EXPIRY", "_TOKEN", "_PASSWORD", "_KEY")) for k in answers))
                    # A saved Customer Portal app needs its secret again. Its settings are otherwise kept.
                    resumed = REPEAT[:count] + FIRST[count:]
                    out = self.invoke(args=ADVANCED, lines=["", *resumed, "cancel"])
                    self.assertIn("Found earlier answers saved on", out)
                    self.assertIn("Console https://console.example.test:7443", out)
                    self.assertIn("Customer Portal expiry  04.05.2031", out)
                    self.assertFalse(list(self.setup.iterdir()))

    def test_resume_before_install(self):
        self.invoke(args=ADVANCED, lines=FIRST + ["1", "corrected.example.test"], ok=False)
        self.assertEqual(json.loads(self.draft().read_bytes())["answers"]["STYRIMP_HOSTNAME"], "corrected.example.test")
        out = self.invoke(args=ADVANCED, lines=["", *REPEAT, "install"], block="build", ok=False)
        self.assertRegex(out, r"saved on \d{4}-\d\d-\d\d at \d\d:\d\d:\d\d UTC")
        for prompt in ("MSP secret (required)", "Partner Center secret (required)", "Customer Portal secret (optional)", "Enter for corrected.example.test",
                       "HTTP port  8080", "Example/Portal", PORTAL):
            self.assertIn(prompt, out)
        self.assertNotIn("Enter for 02.03.2031", out)
        self.assertFalse(list(self.setup.iterdir()))
        before = self.env.read_bytes()
        self.assertIn(b"STYRIMP_PUBLIC_URL='https://corrected.example.test:7443'", before)
        self.assertIn(b"BACKGROUND_JOBS_ENABLED='false'", before)
        out = self.invoke()
        self.assertIn("Resuming from build", out)
        self.assertNotIn("Found earlier answers", out)
        self.assertEqual(self.env.read_bytes(), before)

    def test_start_over_and_uninstall_draft(self):
        self.invoke(args=ADVANCED, lines=FIRST, ok=False)
        self.assertIn("unfinished none", self.invoke("status"))
        out = self.invoke(args=["--prepare"], lines=["restart", "other.example.test", "", ""])
        self.assertIn("Enter for guest.example.test", out)
        self.assertNotIn("Enter for console.example.test", out)
        self.assertEqual(len(json.loads(self.draft().read_bytes())["answers"]), 3)
        second = self.base / "second"
        out = self.invoke(args=["--prepare"], lines=["second.example.test", "", ""], root=second)
        self.assertNotIn("Found earlier answers", out)
        self.assertEqual(len(list(self.setup.iterdir())), 2)
        self.invoke("uninstall", lines=["uninstall"], root=second)
        self.assertIn("other.example.test", self.draft().read_text())
        self.invoke("uninstall", lines=["cancel"])
        self.assertTrue(self.draft().exists())
        self.assertIn("No STYRIMP installation", self.invoke("uninstall", lines=["uninstall"]))
        self.assertFalse(list(self.setup.iterdir()))
        self.assertFalse(self.root.exists())

    def test_untrusted_draft(self):
        self.invoke(args=["--prepare"], lines=["old.example.test", "", ""])
        draft = self.draft()
        original = draft.read_bytes()
        target = self.base / "target"
        target.write_bytes(original)
        target.chmod(0o600)
        for case in ("symlink", "mode", "truncated", "unknown", "changed", "owner"):
            with self.subTest(case=case):
                draft.unlink()
                if case == "symlink":
                    draft.symlink_to(target)
                else:
                    draft.write_bytes(original)
                    draft.chmod(0o600)
                if case == "mode":
                    draft.chmod(0o640)
                elif case == "truncated":
                    draft.write_bytes(original[:18])
                elif case == "unknown":
                    data = json.loads(original)
                    data["answers"]["AZURE_AD_CLIENT_SECRET"] = SECRET
                    del data["checksum"]
                    data["checksum"] = hashlib.sha256(json.dumps(data, sort_keys=True).encode()).hexdigest()
                    draft.write_text(json.dumps(data, sort_keys=True))
                elif case == "changed":
                    draft.write_bytes(original.replace(b"old.example", b"bad.example"))
                elif case == "owner":
                    if os.geteuid() == 0:
                        os.chown(draft, 1234, -1)
                    else:
                        # Simulate another file owner without requiring root in CI.
                        with (self.source / "deploy/setup_answers.py").open("a") as script:
                            script.write("""
original_lstat = Path.lstat
def different_owner(path):
    info = original_lstat(path)
    if path.suffix == ".json" and path.parent == DIRECTORY:
        return os.stat_result((*info[:4], OWNER + 1, *info[5:]))
    return info
Path.lstat = different_owner
""")
                out = self.invoke(args=["--prepare"], lines=["fresh.example.test", "", ""])
                self.assertIn("Starting fresh", out)
                self.assertNotIn("Enter for old.example.test", out)
                self.assertFalse(draft.is_symlink())
                self.assertIn("fresh.example.test", self.draft().read_text())
                self.assertEqual(target.read_bytes(), original)

    def test_newer_release_keeps_prepared_addresses(self):
        self.invoke(args=["--prepare"], lines=["old.example.test", "", ""])
        (self.source / "VERSION").write_text("0.1.2")
        self.assertIn("Enter for old.example.test", self.invoke(args=["--prepare"], lines=["", "", "", ""]))

    def test_partner_center_follows_the_corrected_tenant(self):
        corrected = "20000000-0000-0000-0000-000000000001"
        other = "20000000-0000-0000-0000-000000000002"
        out = self.invoke(args=ADVANCED, lines=QUESTIONS + ["7", corrected], ok=False)
        self.assertIn("Partner Center now uses the same tenant ID", out)
        self.assertNotIn("PARTNER_CENTER_TENANT_ID", json.loads(self.draft().read_bytes())["answers"])
        again = [corrected if value == TENANT else value for value in REPEAT]
        again[4] = other
        self.invoke(args=ADVANCED, lines=["", *again, "install"], block="build", ok=False)
        self.assertEqual(self.env.read_text().count(other), 2)

    def test_unwritable_draft_does_not_stop_setup(self):
        self.setup.mkdir(mode=0o700)
        (self.setup / (hashlib.sha256(str(self.root).encode()).hexdigest() + ".json")).mkdir()
        out = self.invoke(lines=GUIDED + ["install"], block="build", ok=False)
        self.assertEqual(out.count("Answers cannot be saved"), 1)
        self.assertIn("STYRIMP_HOSTNAME='console.example.test'", self.env.read_text())

    def test_busy_default_port_is_explained_first(self):
        out = self.invoke(lines=GUIDED[:1] + ["", "8080"] + GUIDED[1:] + ["cancel"], block="port80")
        self.assertLess(out.index("Port 80 is unavailable"), out.index("HTTP port (required): "))
        self.assertIn("cancel deletes the saved answers", out)

    def test_config_ignores_draft(self):
        self.invoke(args=["--prepare"], lines=["old.example.test", "", ""])
        draft = self.draft()
        before = draft.stat().st_mtime_ns
        for args, lines, ok in ((["--check"], [], True), (["--non-interactive"], [], False),
                                (["--config", "answers"], ["internal", "cancel"], True), (AUTO, [], True)):
            out = self.invoke(args=args, lines=lines, ok=ok)
            self.assertNotIn("earlier answers", out)
            self.assertNotIn("old.example.test", out)
            # An installation takes over. Everything else leaves the draft alone.
            self.assertEqual(args == AUTO or draft.stat().st_mtime_ns == before, True)
        self.assertFalse(draft.exists())
        self.assertIn("STYRIMP_HOSTNAME='console.example.test'", self.env.read_text())
        self.invoke("uninstall", lines=["uninstall"])
        self.assertFalse(draft.exists())

    def test_expiry_dates(self):
        answers = self.base / "answers"
        base = answers.read_text() + "AZURE_AD_CLIENT_SECRET_EXPIRY="
        for invalid in ("29.02.2031", "1.02.2032", "2032-01-01"):
            answers.write_text(base + invalid + "\n")
            self.assertIn("DD.MM.YYYY", self.invoke(args=AUTO, ok=False))
        answers.write_text(base + "29.02.2032\nPARTNER_CENTER_CLIENT_SECRET_EXPIRY=01.10.2031\n")
        self.invoke(args=AUTO)
        self.assertIn("AZURE_AD_CLIENT_SECRET_EXPIRY='29.02.2032'", self.env.read_text())
        self.assertIn("PARTNER_CENTER_CLIENT_SECRET_EXPIRY='01.10.2031'", self.env.read_text())

    def test_staff_setup_uses_one_partner_directory_and_only_staff_roles(self):
        answers = self.base / "answers"
        base = answers.read_text()
        answers.write_text(base + f"PARTNER_CENTER_TENANT_ID={PARTNER}\n")
        self.assertIn("same partner directory", self.invoke(args=AUTO, ok=False))
        self.assertFalse(self.env.exists())
        answers.write_text(base)
        out = self.invoke(args=AUTO)
        self.assertLess(out.index("needs acct"), out.index("MSP received a token"))
        self.assertIn("cannot verify acct", out)
        instructions = out.split("Machine installed.")[-1]
        self.assertIn("Partner.Admin", instructions)
        self.assertEqual(instructions.count("/msp/login"), 1)
        for text in ("Partner.DeviceOperator", "acct", "STYRIMP - Customer Portal", "redirect URI"):
            self.assertNotIn(text, instructions)

    def test_customer_app(self):
        portal = "10000000-0000-0000-0000-000000000004"
        with (self.base / "answers").open("a") as file:
            file.write(f"CUSTOMER_PORTAL_CLIENT_ID={portal}\nCUSTOMER_PORTAL_CLIENT_SECRET={SECRET}\nCUSTOMER_PORTAL_CLIENT_SECRET_EXPIRY=01.02.2032\n")
        out = self.invoke(args=AUTO)
        self.assertIn("/api/customer-auth/callback/customer", out)
        self.assertIn(portal, out)
        self.assertIn("CUSTOMER_PORTAL_CLIENT_SECRET_EXPIRY='01.02.2032'", self.env.read_text())
        self.assertEqual(out.count("/api/customer-auth/callback/customer"), 1)
        self.assertIn(f"CUSTOMER_PORTAL_CLIENT_SECRET='{SECRET}'", self.env.read_text())

    def test_customer_host_answers_and_redirects(self):
        self.stub("getent", '[[ "$*" == "ahosts customers.example.test" ]]')
        answers = self.base / "answers"
        base = answers.read_text() + "STYRIMP_CUSTOMER_HOSTNAME="
        for name, message in (("CONSOLE.example.test", "Use different names"),
                              ("missing.example.test", "does not resolve")):
            answers.write_text(base + name + "\n")
            self.assertIn(message, self.invoke(args=AUTO, ok=False))
        answers.write_text(base + "customers.example.test\nCUSTOMER_PORTAL_CLIENT_ID=10000000-0000-0000-0000-000000000004\n"
                           + f"CUSTOMER_PORTAL_CLIENT_SECRET={SECRET}\n")
        result = self.invoke(args=AUTO)
        self.assertIn("STYRIMP_CUSTOMER_HOSTNAME='customers.example.test'", self.env.read_text())
        self.assertIn("https://customers.example.test/api/customer-auth/callback/customer", result)
        # Staff never sign in on the customer host.
        self.assertNotIn("https://customers.example.test/api/auth/callback/azure-ad", result)

    def test_customer_secret_cannot_be_spaces(self):
        with (self.base / "answers").open("a") as file:
            file.write("CUSTOMER_PORTAL_CLIENT_SECRET='   '\n")
        self.assertIn("Enter the STYRIMP - Customer Portal secret", self.invoke(args=AUTO, ok=False))

    def test_partial_customer_app(self):
        with (self.base / "answers").open("a") as file:
            file.write(f"CUSTOMER_PORTAL_CLIENT_SECRET={SECRET}\n")
        self.assertIn("Customer sign-in stays off", self.invoke(args=AUTO))
        self.assertIn("CUSTOMER_PORTAL_CLIENT_ID=''", self.env.read_text())

    def test_without_customer_app(self):
        self.assertNotIn("/api/customer-auth/", self.invoke(args=AUTO))
        self.assertIn("CUSTOMER_PORTAL_CLIENT_SECRET=''", self.env.read_text())
        self.assertIn("AZURE_AD_CLIENT_SECRET_EXPIRY=''", self.env.read_text())

    def test_preflight(self):
        self.assertIn("passed", self.invoke(args=["--check"]))
        out = self.invoke(args=["--check"], ok=False,
                          block="os,arch,root,resources,systemd,zone,openssl,engine,compose,disk,network,container")
        for message in ["Guest Linux", "Architecture", "administrator", "CPUs", "memory", "systemd", "Europe/Vienna",
                        "OpenSSL", "Docker Engine", "Compose", "Docker disk", "Installation disk", "api.nuget.org"]:
            self.assertTrue(any("blocked" in line and message in line for line in out.splitlines()), out)
        self.assertIn("dedicated Linux VM", out)
        blocked = self.invoke(args=["--check", "--install-docker"], block="container,missing,compose", ok=False)
        self.assertIn("download.docker.com", blocked)
        self.assertIn("deploy/install-docker.sh", blocked)
        self.assertNotIn("Will install after review", blocked)
        self.assertNotIn("Container guest detected", blocked)
        self.assertIn("attention", self.invoke(args=["--check", "--install-docker"], block="missing,compose"))
        self.assertIn("blocked", self.invoke(args=["--check"], block="foreign", ok=False))
        self.assertFalse(self.root.exists())

    def test_credential_refusals(self):
        for code, field, reason in [(90002, "TENANT_ID", "Tenant not found"), (900023, "TENANT_ID", "Invalid tenant"),
                                    (700016, "CLIENT_ID", "Application not found"), (7000112, "CLIENT_ID", "disabled"),
                                    (7000215, "CLIENT_SECRET", "Secret ID"), (7000222, "CLIENT_SECRET", "expired")]:
            with self.subTest(code=code):
                out = self.invoke(args=AUTO, block=str(code), ok=False)
                self.assertIn("AZURE_AD_" + field, out)
                self.assertIn(reason, out)
                self.assertFalse(self.root.exists())
        self.assertNotIn(SECRET, self.calls.read_text())

    def test_credentials_unknown(self):
        for block in ("unreachable", "malformed", "123456", "proxy,unreachable"):
            out = self.invoke(args=AUTO, block=block + ",build", ok=False)
            self.assertIn("attention  STYRIMP - MSP credentials were not checked.", out)
            self.assertNotIn("Microsoft apps connected", out)
            self.assertIn("Installing — build", out)
            self.assertEqual("A configured proxy is not used for this check." in out, "proxy" in block)

    def test_credentials_on_resume(self):
        self.invoke(args=AUTO, block="build", ok=False)
        before = self.env.read_text()
        out = self.invoke(args=AUTO, block="partner,7000222", ok=False)
        self.assertIn("PARTNER_CENTER_CLIENT_SECRET", out)
        self.assertIn("Retry without --non-interactive: ", out)
        retry = out.split("Retry without --non-interactive: ")[1].splitlines()[0]
        self.assertIn("install.sh", retry)
        self.assertNotIn("--non-interactive", retry)
        previous = self.calls.read_text().count("https://api.partnercenter.microsoft.com/.default")
        out = self.invoke(lines=["", "cancel"], block="partner,7000222")
        self.assertEqual(self.calls.read_text().count("https://api.partnercenter.microsoft.com/.default"), previous + 1)
        self.assertIn("Cancelled", out)
        self.assertTrue((self.private / "install-journal/phase").exists())
        self.assertEqual(self.env.read_text(), before)
        out = self.invoke(lines=["corrected_secret", "30.06.2031"], block="partner,7000222")
        self.assertNotIn("corrected_secret", out + self.calls.read_text())
        self.assertEqual(self.env.read_text(), before.replace("PARTNER_CENTER_CLIENT_SECRET='" + SECRET,
                                                              "PARTNER_CENTER_CLIENT_SECRET='corrected_secret")
                         .replace("PARTNER_CENTER_CLIENT_SECRET_EXPIRY=''", "PARTNER_CENTER_CLIENT_SECRET_EXPIRY='30.06.2031'"))

    def test_enter_keeps_answers(self):
        sys.path.insert(0, str(DEPLOY))
        self.addCleanup(sys.path.remove, str(DEPLOY))
        import questions
        answers = {"STYRIMP_HOSTNAME": "console.example.test", "STYRIMP_TLS_MODE": "internal"}
        for adding, typed in ((False, ["", "", "install"]), (True, ["install", "", "install", "yes"])):
            left = iter(typed)
            with mock.patch.multiple(questions, relevant=lambda *_: False, review=lambda *_: [], certificate=lambda _: None,
                                     check_credentials=lambda *_: True), \
                    mock.patch.object(questions.guest, "check_dns"), mock.patch("builtins.input", lambda _: next(left)):
                self.assertTrue(questions.wizard(dict(answers), self.root, "1.0.0", adding, False))
            self.assertEqual(list(left), [])
        with mock.patch.multiple(questions, relevant=lambda *_: False, review=lambda *_: [], certificate=lambda _: None), \
                mock.patch.object(questions.guest, "check_dns"), mock.patch("builtins.input", lambda _: "cancel"):
            self.assertFalse(questions.wizard(dict(answers), self.root, "1.0.0", False, False))

    def test_resume_wrong_tenant(self):
        self.invoke(args=AUTO, block="build", ok=False)
        corrected = "20000000-0000-0000-0000-000000000001"
        out = self.invoke(lines=["tenant", corrected], block="700016")
        self.assertIn("STYRIMP - Partner Center now uses the same tenant ID.", out)
        self.assertNotIn("Saved tenant ID", out)
        self.assertIn(f"AZURE_AD_TENANT_ID='{corrected}'", self.env.read_text())
        self.assertIn(f"PARTNER_CENTER_TENANT_ID='{corrected}'", self.env.read_text())

    def test_retained_bootstrap_secret(self):
        self.invoke(args=AUTO)
        before = self.env.read_bytes()
        self.invoke("uninstall", lines=["uninstall"])
        for code in ("700016", "90002"):
            self.assertIn("TENANT_ID" if code == "90002" else "CLIENT_ID",
                          self.invoke(args=AUTO, block=code, ok=False))
        out = self.invoke(args=AUTO, block="7000215,build", ok=False)
        self.assertIn("The console may hold a newer secret.", out)
        self.assertTrue((self.private / "install-journal/retained").exists())
        out = self.invoke(block="partner,7000222")
        self.assertIn("The console may hold a newer secret.", out)
        self.assertEqual(self.env.read_bytes(), before)

    def test_retained_original_app_refused(self):
        self.invoke(args=AUTO)
        before = self.env.read_bytes()
        for args, refused, replacement in (([], "700016", "msp-active"), (AUTO, "partner,7000112", "partner-active")):
            self.invoke("uninstall", lines=["uninstall"])
            self.calls.write_text("")
            out = self.invoke(args=args, block=refused + "," + replacement)
            self.assertIn("attention  Microsoft refused the original", out)
            self.assertIn("Using the saved replacement", out)
            calls = self.calls.read_text()
            self.assertLess(calls.index("active-replacement"), calls.index("up -d"))
            self.assertEqual(self.env.read_bytes(), before)

    def test_retained_replacement_required_on_resume(self):
        self.invoke(args=AUTO)
        self.invoke("uninstall", lines=["uninstall"])
        self.invoke(args=AUTO, block="build", ok=False)
        self.calls.write_text("")
        for args, block in ((AUTO, "7000112,partner-active"), ([], "partner,700016,msp-active"),
                            (AUTO, "700016,unreadable")):
            out = self.invoke(args=args, block=block, ok=False)
            self.assertIn("Cannot verify an active replacement", out)
            self.assertIn("docs/INSTALL.md", out)
            self.assertIn(f"correct it in {self.env}", " ".join(out.split()))
            self.assertNotIn("up -d", self.calls.read_text())
        self.assertIn("Using the saved replacement", self.invoke(args=AUTO, block="7000112,msp-active"))

    def test_retained_refusal_outlives_an_unreachable_microsoft(self):
        bundle = self.bundle()
        bundle.write_text("good")
        for args in (AUTO, AUTO + ["--images", str(bundle)]):
            self.invoke(args=args)
            self.invoke("uninstall", lines=["uninstall"])
            self.calls.write_text("")
            for block in ("700016", "unreachable", "malformed"):
                self.assertIn("Cannot verify an active replacement", self.invoke(args=args, block=block, ok=False))
            self.invoke("uninstall", lines=["uninstall"])
            self.assertIn("Cannot verify an active replacement", self.invoke(args=args, block="unreachable", ok=False))
            self.assertNotIn("up -d", self.calls.read_text())
            if args == AUTO:  # A corrected ID was never refused. Setup gets past the check to the failing build.
                saved = self.env.read_text()
                self.env.write_text(saved.replace(CLIENT, "30000000-0000-0000-0000-000000000009"))
                self.assertNotIn("Cannot verify", self.invoke(args=args, block="unreachable,build", ok=False))
                self.assertEqual(json.loads((self.private / "refused-apps").read_text()), {})
                record = (self.private / "refused-apps").read_bytes()
                self.assertIn("Saved answers changed", self.invoke(args=args, block="unreachable,corrected", ok=False))
                self.assertEqual((self.private / "refused-apps").read_bytes(), record)
                self.env.write_text(saved.replace(CLIENT, "a0000000-0000-0000-0000-000000000009"))
                self.invoke(args=args, block="700016", ok=False)
                self.env.write_text(saved.replace(CLIENT, "A0000000-0000-0000-0000-000000000009"))
                self.assertIn("Cannot verify an active replacement", self.invoke(args=args, block="unreachable", ok=False))
                self.assertNotIn("Cannot verify", self.invoke(args=args, block="65001,build", ok=False))
                self.env.write_text(saved)
                self.assertIn("Cannot verify an active replacement", self.invoke(args=args, block="700016", ok=False))
            # A rejected secret proves that the original registration is back.
            self.assertNotIn("saved replacement", self.invoke(args=args, block="7000215"))
            self.assertIn("up -d", self.calls.read_text())
            self.assertFalse((self.private / "refused-apps").exists())
            self.invoke("uninstall", ["--delete-data"], ["uninstall", "DELETE DATA"])

    def test_a_waiting_retry_keeps_other_runs_out(self):
        self.invoke(args=AUTO, block="build", ok=False)
        for retained in (False, True):
            if retained:
                self.invoke("uninstall", lines=["uninstall"])
            out = self.invoke(args=AUTO, block="competing")
            self.assertEqual(out.count("competing 1"), 2, out)
            self.assertEqual(out.count("Another operation holds"), 2, out)
            self.assertIn("Machine installed", out)
            self.assertFalse((self.root / ".deleting").exists())

    def test_a_state_change_before_the_lock_stops_setup(self):
        self.assertIn("Installation state changed", self.invoke(args=AUTO, block="appeared", ok=False))
        (self.private / "install-journal").rmdir()
        self.private.rmdir()
        self.invoke(args=AUTO, block="build", ok=False)
        self.calls.write_text("")
        self.assertIn("Installation state changed", self.invoke(args=AUTO, block="vanished", ok=False))
        self.assertNotIn("token", self.calls.read_text())

    def test_a_first_setup_stops_when_a_deletion_failed_meanwhile(self):
        self.assertIn("Deletion stopped", self.invoke(args=AUTO, block="deleting", ok=False))
        self.assertFalse(self.env.exists())
        self.assertFalse((self.private / "install-journal").exists())

    def test_fresh_resume_cannot_use_retained_replacement(self):
        self.invoke(args=AUTO, block="700016,msp-active", ok=False)
        self.invoke(args=AUTO, block="build", ok=False)
        self.invoke(args=AUTO, block="partner,7000112,partner-active", ok=False)
        self.assertNotIn("active-replacement", self.calls.read_text())

    def test_guided_credentials(self):
        lines = GUIDED[:4] + ["", SECRET, "secret", "corrected_secret"] + GUIDED[5:]
        out = self.invoke(lines=lines + ["install"], block="7000215")
        self.assertLess(out.index("Invalid secret"), out.index("2. STYRIMP - Partner Center"))
        self.assertEqual(out.count("MSP client ID ("), 1)
        self.assertEqual(out.count("Review STYRIMP"), 1)
        self.assertIn("A value is required.", out)
        self.assertIn("Review STYRIMP", out.split("Invalid secret")[1])
        self.assertNotIn("corrected_secret", out + self.calls.read_text())
        self.assertIn("AZURE_AD_CLIENT_SECRET='corrected_secret'", self.env.read_text())
        self.assertIn("Daily backups are off", out)
        self.assertIn(str(self.env), out)
        calls = self.calls.read_text()
        self.assertEqual(calls.count("https://graph.microsoft.com/.default"), 2)
        self.assertEqual(calls.count("https://api.partnercenter.microsoft.com/.default"), 1)

    def test_a_secret_pasted_after_a_refusal_stays_hidden_on_a_terminal(self):
        answers = [("Console DNS name", GUIDED[0]), ("Certificate mode", GUIDED[1]), ("MSP tenant ID", TENANT),
                   ("MSP client ID", CLIENT), ("MSP secret", SECRET), ("input stays hidden", "corrected_secret"),
                   ("Partner Center client ID", PARTNER), ("Partner Center secret", SECRET), ("Type install", "install")]
        pid, terminal = pty.fork()
        if pid == 0:
            os.chdir(self.base)
            os.execve("/bin/bash", ["bash", str(self.source / "deploy/install.sh")], self.environment("7000215"))
        output, start, deadline, status = "", 0, time.monotonic() + 40, None
        try:
            while time.monotonic() < deadline:
                if select.select([terminal], [], [], 0.05)[0]:
                    try:
                        chunk = os.read(terminal, 4096)
                    except OSError:
                        break
                    if not chunk:
                        break
                    output += chunk.decode("utf-8", errors="replace")
                elif answers and answers[0][0] in output[start:] and output.endswith(": "):
                    text, answer = answers[0]
                    if answer.endswith("_secret") or answer == SECRET:
                        self.assertFalse(termios.tcgetattr(terminal)[3] & termios.ECHO, text)
                    start = len(output)
                    os.write(terminal, answer.encode() + b"\n")
                    answers.pop(0)
            status = os.waitstatus_to_exitcode(os.waitpid(pid, os.WNOHANG if time.monotonic() >= deadline else 0)[1])
        finally:
            os.close(terminal)
            if status is None or time.monotonic() >= deadline:
                os.kill(pid, signal.SIGKILL)
        self.assertEqual((status, answers), (0, []), output)
        for value in ("corrected_secret", SECRET):
            self.assertNotIn(value, output + self.calls.read_text())
        self.assertIn("AZURE_AD_CLIENT_SECRET='corrected_secret'", self.env.read_text())

    def test_a_secret_pasted_after_a_refusal_is_checked(self):
        lines = GUIDED[:5] + ["corrected_secret"] + GUIDED[5:]
        out = self.invoke(lines=lines + ["install"], block="7000215")
        self.assertIn("Checking the entered value as the new secret.", out)
        self.assertIn("AZURE_AD_CLIENT_SECRET='corrected_secret'", self.env.read_text())

    def test_basic_prompts_and_order(self):
        from certificate_test import material
        chain = self.base / "leaf.pem"
        chain.write_text(material(self.base)["chain"])
        out = self.invoke(lines=[GUIDED[0], "pem", str(chain), str(self.base / "test.key"), *GUIDED[2:], "cancel"])
        self.assertEqual([line.split(" (")[0] for line in self.prompts.read_text().splitlines()], [
            "Console DNS name", "Certificate mode", "PEM chain", "PEM key",
            "STYRIMP - MSP tenant ID", "STYRIMP - MSP client ID", "STYRIMP - MSP secret",
            "STYRIMP - Partner Center client ID", "STYRIMP - Partner Center secret",
            "Type install to continue, an item number to edit it, or cancel: "])
        self.assertLess(out.index("needs acct"), out.index("MSP received a token"))
        self.assertLess(out.index("MSP received a token"), out.index("Partner Center client ID ("))
        self.assertLess(out.index("Partner Center received a token"), out.index("Review STYRIMP"))
        self.assertEqual(self.calls.read_text().count("token /"), 2)
        self.assertIn("Use --advanced", out)

    def test_wrong_client_and_secret_keep_the_draft(self):
        client = "20000000-0000-0000-0000-000000000002"
        out = self.invoke(lines=GUIDED[:5] + [client], block="700016", ok=False)
        self.assertIn("STYRIMP - MSP client ID — Application not found", out)
        self.assertEqual(out.count("MSP secret ("), 1)
        self.assertIn("MSP received a token", out)
        saved = json.loads(self.draft().read_text())["answers"]
        self.assertEqual(saved["AZURE_AD_CLIENT_ID"], client)
        self.assertEqual(saved["AZURE_AD_TENANT_ID"], TENANT)
        out = self.invoke(lines=["", SECRET, PARTNER, SECRET, "secret", "corrected_secret"],
                          block="partner,7000215", ok=False)
        self.assertIn("STYRIMP - Partner Center secret — Invalid secret", out)
        self.assertEqual(out.count("Partner Center client ID ("), 1)
        self.assertEqual(out.count("MSP secret ("), 1)
        self.assertIn("Partner Center received a token", out)
        self.assertNotIn("MSP client ID (", out)
        self.assertEqual(json.loads(self.draft().read_text())["answers"], dict(saved, PARTNER_CENTER_CLIENT_ID=PARTNER))
        self.assertNotIn("corrected_secret", self.calls.read_text())

    def test_swapped_ids_after_interruption(self):
        out = self.invoke(lines=GUIDED[:3] + [PARTNER, SECRET, "later"], block="swapped")
        self.assertIn("The client ID may belong to another app", out)
        self.assertIn("Setup paused", out)
        self.assertEqual(json.loads(self.draft().read_text())["answers"]["AZURE_AD_CLIENT_ID"], PARTNER)
        out = self.invoke(lines=["", SECRET, "client", CLIENT, PARTNER, SECRET, "install"], block="swapped")
        self.assertIn("Machine installed", out)
        self.assertIn(f"AZURE_AD_CLIENT_ID='{CLIENT}'", self.env.read_text())
        self.assertIn(f"PARTNER_CENTER_CLIENT_ID='{PARTNER}'", self.env.read_text())
        self.assertEqual(out.count("MSP secret ("), 1)
        self.assertEqual(self.calls.read_text().count("token /"), 4)
        self.assertFalse(list(self.setup.iterdir()))

    def test_swapped_ids_from_guided_config(self):
        config = self.base / "answers"
        before = config.read_text().replace(CLIENT, "swap").replace(PARTNER, CLIENT).replace("swap", PARTNER)
        config.write_text(before)
        out = self.invoke(args=["--config", "answers"], block="swapped",
                          lines=["internal", "client", CLIENT, PARTNER, "install"])
        self.assertIn("Use separate client IDs", out)
        self.assertIn(f"AZURE_AD_CLIENT_ID='{CLIENT}'", self.env.read_text())
        self.assertIn(f"PARTNER_CENTER_CLIENT_ID='{PARTNER}'", self.env.read_text())
        self.assertEqual(config.read_text(), before)

    def test_swapped_ids_after_interrupted_build(self):
        config = self.base / "answers"
        config.write_text(config.read_text().replace(CLIENT, "swap").replace(PARTNER, CLIENT).replace("swap", PARTNER))
        self.invoke(args=AUTO, block="unreachable,build", ok=False)
        out = self.invoke(lines=["swap"], block="swapped")
        self.assertIn("type swap to switch them", out)
        self.assertIn("MSP received a token", out)
        self.assertIn("Partner Center received a token", out)
        self.assertIn(f"AZURE_AD_CLIENT_ID='{CLIENT}'", self.env.read_text())
        self.assertIn(f"PARTNER_CENTER_CLIENT_ID='{PARTNER}'", self.env.read_text())

    def test_recheck_after_correcting_directory_during_msp_review(self):
        tenant = "20000000-0000-0000-0000-000000000001"
        out = self.invoke(lines=GUIDED + ["4", "30000000-0000-0000-0000-000000000002", "tenant", tenant, "cancel"],
                          block="review-client")
        self.assertIn("Application not found", out)
        self.assertEqual(out.count("MSP received a token"), 2)
        self.assertEqual(out.count("Partner Center received a token"), 2)
        calls = [line for line in self.calls.read_text().splitlines() if line.startswith("token /" + tenant)]
        self.assertEqual(len(calls), 2)
        self.assertIn("graph.microsoft.com", calls[0])
        self.assertIn("api.partnercenter.microsoft.com", calls[1])

    def test_resume_warns_and_continues_on_consent_refusal(self):
        self.invoke(args=AUTO, block="build", ok=False)
        before = self.env.read_bytes()
        out = self.invoke(block="partner,65001")
        self.assertIn("Check the tenant ID and web app in Partner Center App management", out)
        self.assertIn("Partner Center credentials were not checked. Continuing", out)
        self.assertIn("Machine installed", out)
        self.assertFalse(self.prompts.exists())
        self.assertEqual(self.env.read_bytes(), before)

    def test_resource_error_offers_directory_correction_and_retry(self):
        tenant = "20000000-0000-0000-0000-000000000001"
        out = self.invoke(lines=GUIDED + ["retry", "back", "tenant", tenant, "cancel"], block="partner,500011")
        self.assertEqual(out.count("Check the tenant ID and web app in Partner Center App management"), 2)
        self.assertIn("Press Enter to retry, type later to pause or back to correct a value", out)
        self.assertIn("Partner Center received a token", out)
        self.assertEqual(self.calls.read_text().count("token /" + tenant), 2)

    def test_rejected_config_secret_asks_for_expiry_again(self):
        config = self.base / "answers"
        config.write_text(config.read_text() + "STYRIMP_TLS_MODE=internal\nPARTNER_CENTER_CLIENT_SECRET_EXPIRY=01.02.2031\n")
        for options, before, after in (([], [], []), (ADVANCED, ["", "", ""], [""] * 6)):
            with self.subTest(options=options):
                out = self.invoke(args=["--config", "answers", *options], block="partner,7000215",
                                  lines=[*before, "secret", "corrected_secret", "03.04.2032", *after, "cancel"])
                message = out.split("Partner Center secret — Invalid secret")[1]
                self.assertIn("Key from App management", message)
                self.assertNotIn("Certificates & secrets", message)
                self.assertEqual(message.count("Partner Center expiry ("), 1)
                self.assertIn("Partner Center expiry  03.04.2032", message)
                self.assertNotIn("01.02.2031", message)
                self.assertIn("01.02.2031", config.read_text())

    def test_unchecked_app_retried_at_approval(self):
        out = self.invoke(lines=GUIDED + ["install"], block="partner,offline-first")
        self.assertLess(out.index("Partner Center credentials were not checked"), out.index("Review STYRIMP"))
        self.assertLess(out.index("Review STYRIMP"), out.index("Partner Center received a token"))
        calls = self.calls.read_text()
        self.assertEqual(calls.count("graph.microsoft.com/.default"), 1)
        self.assertEqual(calls.count("api.partnercenter.microsoft.com/.default"), 2)

    def test_still_offline_at_approval_checks_only_once_more(self):
        out = self.invoke(lines=GUIDED + ["install"], block="unreachable")
        self.assertIn("Overview > Find customers", out)
        self.assertIn("Machine installed", out)
        self.assertEqual(self.calls.read_text().count("token /"), 4)

    def test_rejection_at_approval_requires_new_review(self):
        out = self.invoke(lines=GUIDED + ["install", "secret", "corrected_secret", "cancel"],
                          block="offline-first,7000215")
        self.assertEqual(out.count("Review STYRIMP"), 2)
        self.assertEqual(out.count("Partner Center received a token"), 1)
        self.assertFalse(self.root.exists())

    def test_consent_retry_later_and_back(self):
        out = self.invoke(lines=GUIDED[:5] + ["later"], block="65001")
        self.assertIn("Check admin consent", out)
        self.assertIn("Setup paused", out)
        self.assertFalse(self.root.exists())
        self.assertIn(CLIENT, self.draft().read_text())
        out = self.invoke(lines=["", SECRET, "retry", PARTNER, SECRET, "cancel"],
                          block="once,65001")
        self.assertIn("Review STYRIMP", out)
        self.assertEqual(out.count("MSP secret ("), 1)
        self.assertFalse(list(self.setup.iterdir()))
        out = self.invoke(lines=GUIDED + ["back", "secret", "corrected_secret", "cancel"], block="partner,90094")
        self.assertIn("Partner Center received a token", out)
        self.assertEqual(out.count("MSP received a token"), 1)
        self.assertEqual(out.count("Partner Center secret ("), 2)

    def test_propagation_and_shared_directory_recheck(self):
        out = self.invoke(lines=GUIDED + ["retry", "cancel"], block="partner,700016,once")
        self.assertIn("Microsoft may need time", out)
        self.assertIn("Partner Center received a token", out)
        self.assertEqual(out.count("Partner Center secret ("), 1)
        tenant = "20000000-0000-0000-0000-000000000001"
        out = self.invoke(lines=GUIDED + ["tenant", tenant, "cancel"], block="partner,700016")
        self.assertEqual(out.count("MSP received a token"), 2)
        self.assertEqual(out.count("Partner Center received a token"), 1)
        self.assertEqual(out.count("MSP secret ("), 1)
        self.assertEqual(self.calls.read_text().count("token /" + tenant), 2)

    def test_edit_rechecks_only_affected_apps(self):
        out = self.invoke(lines=GUIDED + ["4", "20000000-0000-0000-0000-000000000002",
                                         "3", "20000000-0000-0000-0000-000000000001", "cancel"])
        self.assertEqual(out.count("MSP received a token"), 3)
        self.assertEqual(out.count("Partner Center received a token"), 2)
        self.assertEqual(out.count("MSP secret ("), 1)

    def test_unattended_answers_unchanged(self):
        answers = self.base / "answers"
        with answers.open("a") as file:
            file.write("STYRIMP_HTTP_PORT=8080\nSTYRIMP_HTTPS_PORT=7443\nSTYRIMP_EXTERNAL_HOSTNAME=proxy.example.test\n"
                       "BACKGROUND_JOBS_ENABLED=false\nUPDATE_REPOSITORY=Example/Portal\n"
                       "AZURE_AD_CLIENT_SECRET_EXPIRY=01.02.2032\nPARTNER_CENTER_CLIENT_SECRET_EXPIRY=02.03.2033\n")
        before = answers.read_text()
        out = self.invoke(args=AUTO, block="65001")
        self.assertIn("STYRIMP - MSP credentials were not checked", out)
        self.assertEqual(answers.read_text(), before)
        self.assertFalse(self.prompts.exists())
        self.assertLess(out.index("Review STYRIMP"), out.index("needs acct"))
        for line in before.splitlines():
            key, _, value = line.partition("=")
            self.assertIn(f"{key}='{value}'", self.env.read_text())

    def test_dns_and_runtime_hosts(self):
        bundle = self.bundle()
        bundle.touch()
        args = ["--check", "--config", "answers", "--images", str(bundle)]
        out = self.invoke(args=args, block="network,no-dns")
        for host in ("login.microsoftonline.com", "graph.microsoft.com", "api.partnercenter.microsoft.com"):
            self.assertIn("attention  " + host, out)
        self.assertIn("console.example.test does not resolve", out)
        self.assertIn("192.0.2.1", out)
        out = self.invoke(args=args, block="wrong-dns")
        self.assertIn("console.example.test resolves to 192.0.2.9", out)
        self.assertIn("192.0.2.1", out)
        self.assertIn("proxy or NAT", out)
        self.assertNotIn("attention  console", self.invoke(args=args))
        self.assertNotIn("token ", self.calls.read_text())

    def test_dns_local_records(self):
        args = ["--check", "--config", "answers"]
        hosts = self.units / "hosts"
        hosts.write_text("127.0.1.1 console.example.test\n::1 console.example.test\n")
        out = self.invoke(args=args, block="loopback")
        self.assertIn("resolves only through /etc/hosts", out)
        self.assertIn("Guest addresses: 192.0.2.1.", out)
        hosts.write_text("192.0.2.1 guest console.example.test\n")
        self.assertIn("resolves only through /etc/hosts", self.invoke(args=args))
        hosts.write_text("")
        out = self.invoke(args=args, block="mixed,wrong-dns")
        self.assertIn("resolves to 192.0.2.9", out)
        self.assertNotIn("127.0.0.1", out)
        self.assertNotIn("attention  console", self.invoke(args=args, block="mixed"))
        self.stub("ip", "exit 1")
        self.assertIn("Guest addresses: unknown", self.invoke(args=args))

    def test_separate_image_store(self):
        out = self.invoke(args=["--check"], block="store", ok=False)
        self.assertIn("passed     Docker disk", out)
        self.assertIn("blocked    containerd images disk at /data/images, 12 MiB free", out)
        self.assertFalse(self.root.exists())

    def test_guided_correction_and_cancel(self):
        out = self.invoke(lines=[GUIDED[0], "8443", "9443", "check again", "8080", "internal", "bad",
                                 *GUIDED[2:], "cancel"], block="port443,port80")
        self.assertIn("Port 8443", out)
        self.assertIn("fixture-proxy", out)
        self.assertIn("Port 9443", out)
        self.assertIn("complete GUID", out)
        self.assertIn("https://console.example.test:9443/api/auth/callback/azure-ad", out)
        self.assertIn("HTTP port  8080", out)
        self.assertIn("No installation changes made.", out)
        self.assertFalse(self.root.exists())

    def bundle(self):
        # images_test.py covers the bundle itself. Here only the way through the installer counts.
        with (self.source / "deploy/images.py").open("a") as script:
            script.write("""
import os
def platform():
    return "linux/amd64"
def load(path, version, target, names, trial):
    require(path.read_text() == "good", "Image checksum mismatch. Download both files again.")
    Path(os.environ["CALLS"]).open("a").write(f"loaded {path} {version} {trial} {len(names)}\\n")
""")
        bundle = self.base / "styrimp-images-0.1.1-amd64.tar.gz"
        Path(str(bundle) + ".sha256").touch()
        return bundle

    def test_image_bundle(self):
        bundle = self.bundle()
        args = AUTO + ["--images", str(bundle)]
        self.assertIn("blocked    Image bundle", self.invoke(args=args, ok=False, block="network"))
        self.assertFalse(self.root.exists())
        bundle.write_text("bad")
        out = self.invoke(args=args, ok=False, block="network")
        self.assertIn("Image checksum mismatch", out)
        self.assertIn("--build", out)
        self.assertNotIn("Check registry access", out)
        self.assertIn("No registry download", out)
        bundle.write_text("good")
        self.assertIn("Machine installed", self.invoke(block="network"))
        calls = self.calls.read_text()
        self.assertIn(f"loaded {bundle} 0.1.1 False 4", calls)
        self.assertIn("up -d --no-build --pull never", calls)
        self.assertNotIn("build --pull\n", calls)
        self.assertFalse(list(self.root.glob("releases/*/styrimp-images-*")))

    def test_bundle_after_local_start_failure(self):
        self.invoke(args=AUTO, block="failedstart", ok=False)
        bundle = self.bundle()
        bundle.write_text("good")
        self.invoke(args=["--images", str(bundle)], block="network")
        self.assertIn(f"loaded {bundle}", self.calls.read_text())

    def test_bundle_retry_after_start(self):
        bundle = self.bundle()
        bundle.write_text("good")
        args = AUTO + ["--images", str(bundle)]
        self.invoke(args=args, block="failedstart", ok=False)
        self.invoke(args=args, block="tempdisk,imagedisk,network")
        self.assertEqual(self.calls.read_text().count("loaded "), 1)

    def test_different_bundle_after_start(self):
        bundle = self.bundle()
        bundle.write_text("good")
        self.invoke(args=AUTO + ["--images", str(bundle)], block="failedstart", ok=False)
        replacement = self.source / bundle.name
        replacement.write_text("good")
        Path(str(replacement) + ".sha256").touch()
        self.invoke(args=["--images", str(replacement)], block="network")
        self.assertIn(f"loaded {replacement}", self.calls.read_text())
        self.assertEqual(self.calls.read_text().count("loaded "), 2)

    def test_pruned_images_are_loaded_again(self):
        bundle = self.bundle()
        bundle.write_text("good")
        self.invoke(args=AUTO + ["--images", str(bundle)], block="failedstart", ok=False)
        self.invoke(block="pruned")
        self.assertEqual(self.calls.read_text().count("loaded "), 2)

    def test_build_cleanup_locked(self):
        self.invoke(args=AUTO, block="failedstart", ok=False)
        with (self.source / "deploy/images.py").open("a") as script:
            script.write("""
import fcntl, os
def cleanup_imports():
    with (Path(os.environ["STYRIMP_INSTALL_ROOT"]) / ".updater/lock").open() as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            pass
        else:
            raise AssertionError("Cleanup ran outside the lock")
    with Path(os.environ["CALLS"]).open("a") as out:
        print("cleanup under lock", file=out)
    if os.environ["BLOCK"] == "cleanup":
        raise Problem("Cannot list staging images. Check Docker and retry.")
""")
        self.invoke(args=["--build", "--check"])
        self.assertNotIn("cleanup under lock", self.calls.read_text())
        out = self.invoke(args=["--build"], block="cleanup", ok=False)
        self.assertIn("Cannot list staging images", out)
        self.assertNotIn("Traceback", out)
        self.assertEqual(self.calls.read_text().count("cleanup under lock"), 1)
        self.invoke(args=["--build"])
        self.assertEqual(self.calls.read_text().count("cleanup under lock"), 2)

    def test_local_build_after_bundle(self):
        bundle = self.bundle()
        bundle.write_text("bad")
        self.invoke(args=AUTO + ["--images", str(bundle)], ok=False)
        saved = self.private / "install-journal/images"
        self.assertTrue(saved.exists())
        bundle.unlink()
        self.assertIn("--build", self.invoke(ok=False))
        self.invoke(args=["--build", "--images", str(bundle)], ok=False)
        self.invoke(args=["--build", "--check"])
        self.assertTrue(saved.exists())
        self.invoke(args=["--build"], block="build", ok=False)
        self.assertFalse(saved.exists())
        self.invoke()
        self.assertEqual(self.calls.read_text().count("build --pull"), 2)

    def test_bundle_preflight(self):
        bundle = self.bundle()
        bundle.write_text("good")
        args = ["--check", "--images", str(bundle)]
        for block, label in (("tempdisk", "/var/tmp"), ("imagedisk", "Free at least 6144")):
            self.assertIn(label, self.invoke(args=args, block=block, ok=False))
        for bad in ("0.1.2-amd64", "0.1.1-arm64"):
            path = self.base / f"styrimp-images-{bad}.tar.gz"
            path.touch()
            Path(str(path) + ".sha256").touch()
            self.assertIn("blocked    Bundle name", self.invoke(args=args[:-1] + [str(path)], ok=False))
        Path(str(bundle) + ".sha256").unlink()
        self.assertIn("blocked    Bundle checksum", self.invoke(args=args, ok=False))
        self.assertIn("--build", self.invoke(args=AUTO + args[1:], ok=False))
        self.assertFalse(self.root.exists())

    def test_docker_consent(self):
        out = self.invoke(args=["--install-docker"], lines=GUIDED + ["install", "no", "cancel"], block="missing,compose")
        self.assertIn("download.docker.com", out)
        self.assertIn("docker.service", out)
        self.assertFalse(self.root.exists())
        self.assertIn("Cancelled. No installation changes made.", out)

    def test_guided_success(self):
        out = self.invoke(lines=GUIDED + ["install"])
        self.assertIn("Waiting for first sign-in", out)
        self.assertIn("STYRIMP_HTTP_PORT='80'", self.env.read_text())
        self.assertIn("update.sh", self.invoke(args=AUTO, ok=False))
        self.assertFalse((self.private / "install-journal").exists())

    def resume(self, step):
        out = self.invoke(args=AUTO, block=step, ok=False)
        self.assertIn("Retry sudo", out)
        self.assertIn(step, out)
        failure = (self.private / "install-journal/failure").read_text()
        self.assertNotIn(SECRET, failure)
        self.assertIn("disk full" if step == "build" else "Interrupted", failure)
        before = self.env.read_bytes()
        (self.base / "answers").unlink()
        log = self.private / "failure-private.log"
        if step == "build":
            self.assertEqual(log.stat().st_mode & 0o777, 0o600)
            self.assertIn("no space left", log.read_text())
            self.assertNotIn(SECRET, log.read_text())
        out = self.invoke(args=AUTO, block="network,disk" if step == "start" else "")
        self.assertIn("Resuming", out)
        self.assertIn("Ignoring", out)
        self.assertFalse(log.exists())
        self.assertEqual(before, self.env.read_bytes())
        self.assertEqual(self.env.stat().st_mode & 0o777, 0o600)
        self.assertNotIn(SECRET, self.calls.read_text())

    def test_certificate_and_invalid_secret(self):
        from certificate_test import material
        pair = material(self.base)
        chain = self.base / "leaf.pem"
        chain.write_text(pair["chain"])
        pfx = self.source / "private.pfx"
        subprocess.run(["openssl", "pkcs12", "-export", "-out", pfx, "-in", chain,
                        "-inkey", self.base / "test.key", "-passout", "stdin"],
                       input=b"test-password\n", check=True, capture_output=True)
        out = self.invoke(lines=[GUIDED[0], "pfx", str(pfx), "wrong-password"], ok=False)
        self.assertIn(str(pfx), self.draft().read_text())
        out += self.invoke(lines=["", "test-password", TENANT, CLIENT, "invalid'quote",
                                  *GUIDED[4:], "install"])
        self.assertIn("PFX password (required)", out)
        self.assertIn("Remove single quotes", out)
        self.assertIn("Check certificate format", out)
        self.assertNotIn("test-password", out)
        self.assertNotIn("wrong-password", out)
        self.assertIn("BEGIN CERTIFICATE", (self.root / "certs/tls.crt").read_text())
        self.assertFalse((self.root / "current/private.pfx").exists())

    def test_build_recovery(self):
        self.resume("build")

    def test_interrupt_start(self):
        self.resume("start")
        self.assertEqual(self.calls.read_text().count("build --pull"), 1)

    def test_status_and_diagnostics(self):
        installed = self.invoke(args=AUTO)
        self.assertIn("certificate-reload.sh authority", installed)
        self.assertIn("/msp/login", installed)
        out = self.invoke("status")
        self.assertIn("local API and web ready", out)
        self.assertIn("certificate expiry", out)
        self.assertIn("Machine installed", out)
        self.assertIn("Waiting for first sign-in", out)
        self.assertNotIn("Microsoft apps connected", out)
        self.assertIn("https://console.example.test/msp/login", out)
        for block in ("nostatus", "malformedstatus", "staff", "partneronly", "connected"):
            state = self.invoke("status", block=block)
            self.assertEqual("Microsoft apps connected" in state, block == "connected")
            self.assertEqual("Waiting for first sign-in" in state, block == "partneronly")
            self.assertEqual("2026-01-02 UTC" in state, block in ("staff", "connected"))
            self.assertEqual("status unavailable" in state, block in ("nostatus", "malformedstatus"))
            if block == "connected":
                self.assertIn("2026-01-03 UTC", state)
                self.assertNotIn("/msp/login", state)
        for block in ("pending", "unreadable"):
            state = self.invoke("status", block=block)
            self.assertIn("status unavailable", state)
            self.assertIn("/msp/login", state)
            self.assertNotIn("Microsoft apps connected", state)
        self.calls.write_text("")
        self.assertIn("status unavailable", self.invoke("status", block="foreign"))
        self.assertNotIn("staff-binding", self.calls.read_text())
        state = self.invoke("status", block="stopped")
        self.assertIn("not ready", state)
        self.assertIn("Showing saved Microsoft results only", state)
        self.assertIn("2026-01-02 UTC", state)
        self.assertNotIn("Machine installed", state)
        self.assertIn("Caddy renews", out)
        self.assertIn("services\n  postgres", out)
        self.invoke("diagnostics")
        report = next(self.private.glob("diagnostics-*.json"))
        self.assertEqual(report.stat().st_mode & 0o777, 0o600)
        for value in (SECRET, CLIENT, TENANT, PARTNER, "console.example.test"):
            self.assertNotIn(value, report.read_text())
        self.assertNotIn("service log counts", json.loads(report.read_text()))

    @unittest.skipUnless(os.geteuid() and any(Path("/usr/lib/postgresql").glob("*/bin/initdb")),
                         "The disposable PostgreSQL fixture needs initdb and an unprivileged user.")
    def test_status_query_with_postgres(self):
        from restore_test import Site
        folder = self.base / "database"
        folder.mkdir()
        site = Site(folder)
        self.addCleanup(site.close)
        # Reuse the restore fixture's Unix socket and Docker shim for the real staff_query.
        with (site.root / "styrimp.env").open("a") as env:
            env.write(f"AZURE_AD_CLIENT_ID='{CLIENT}'\nAZURE_AD_TENANT_ID='{TENANT}'\n"
                      "STYRIMP_PUBLIC_URL='https://console.example.test:7443'\n")
        site.sql("styrimp", f"""
            ALTER TABLE customers ADD COLUMN id uuid DEFAULT '{CLIENT}',
                ADD COLUMN pc_last_verified_at timestamptz, ADD COLUMN licenses_last_sync_success_at timestamptz;
            CREATE TABLE audit_events (action text, result text, detail jsonb, created_at timestamptz, customer_id uuid, target_id uuid);
            INSERT INTO audit_events VALUES
              ('staff_membership.confirmed', 'success', '{{"clientId":"{PARTNER}","tenantId":"{TENANT}"}}', now(), null),
              ('staff_membership.confirmed', 'failure', '{{"clientId":"{CLIENT}","tenantId":"{TENANT}"}}', now(), null),
              ('autopilot.partner_center_sync.completed', 'failure', '{{}}', now(), '{CLIENT}');
        """)
        self.stub("openssl", "exit 1")
        self.stub("docker", """
case "$*" in
  "context show") echo default ;;
  *" api --client-secrets staff-binding --activated-at") echo "${STAFF_BINDING-installation}" ;;
  *) exec "$T/bin/docker" "$@" ;;
esac
""")
        env = dict(site.environment, PATH=f"{self.bin}:{site.environment['PATH']}", BLOCK="", CUT="", FAIL="",
                   DOCKER_CONTEXT="", DOCKER_HOST="", CALLS=str(self.calls))

        def status():
            return subprocess.run(["bash", site.root / "current/deploy/status.sh"], env=env,
                                  check=True, capture_output=True, text=True, timeout=20).stdout
        self.assertIn("https://console.example.test:7443/msp/login", status())
        site.sql("styrimp", f"""INSERT INTO audit_events VALUES ('staff_membership.confirmed', 'success',
            '{{"clientId":"{CLIENT}","tenantId":"{TENANT}"}}', '2025-01-03T00:15:00+01:00', null)""")
        self.assertIn("Administrator signed in on 2025-01-02 UTC. Waiting", status())
        site.sql("styrimp", "UPDATE customers SET pc_last_verified_at = '2025-01-04T00:00:00Z'")
        self.assertIn("Microsoft apps connected. Administrator sign-in 2025-01-02 UTC, Partner Center read 2025-01-04 UTC", status())

        # The same client ID can be activated many times. Neither an earlier
        # generation nor a proof predating activation is sufficient.
        for app, generation, day in ((PORTAL, CLIENT, 5), (CLIENT, PARTNER, 7)):
            env["STAFF_BINDING"] = f"{app}/{generation}/2025-01-0{day}T00:00:00.0000000Z"
            detail = json.dumps(dict(clientId=app, tenantId=TENANT))
            site.sql("styrimp", f"""INSERT INTO audit_events VALUES
                ('staff_membership.confirmed', 'success', '{detail}', '2025-01-01', null, '{generation}'),
                ('staff_membership.confirmed', 'success', '{detail}', '2025-02-01', null, '{TENANT}'),
                ('staff_membership.confirmed', 'success', '{detail}', now() + interval '1 day', null, '{generation}')""")
            self.assertIn("Waiting for first sign-in", status())
            site.sql("styrimp", f"""INSERT INTO audit_events VALUES
                ('staff_membership.confirmed', 'success', '{detail}', '2025-01-0{day}T00:00:00Z', null, '{generation}')""")
            self.assertIn(f"Microsoft apps connected. Administrator sign-in 2025-01-0{day} UTC", status())
        env["STAFF_BINDING"] = f"{CLIENT}/{PARTNER}"
        self.assertIn("status unavailable", status())

    def test_legacy_uninstall_uses_original_project_and_volumes(self):
        self.invoke(args=AUTO)
        legacy = self.root / "skye.env"
        self.env.rename(legacy)
        legacy.write_text(legacy.read_text().replace("STYRIMP_", "SKYE_").replace("'styrimp'", "'skye'"))
        docker = self.bin / "docker"
        docker.write_text(docker.read_text().replace("styrimp_pgdata", "skye_pgdata").replace("styrimp/pgdata", "skye/pgdata"))
        self.calls.write_text("")
        self.invoke("uninstall", ["--delete-data"], ["uninstall", "DELETE DATA"], block="scoped")
        calls = self.calls.read_text()
        self.assertIn("--project-name skye", calls)
        self.assertIn("volume rm skye_pgdata", calls)
        self.assertNotIn("volume rm styrimp_", calls)
        self.assertFalse(legacy.exists())

    def test_uninstall_without_environment_file_needs_proof_of_the_project(self):
        self.invoke(args=AUTO)
        self.env.unlink()
        docker = self.bin / "docker"
        fake = docker.read_text()
        delete = ("uninstall", ["--delete-data"], ["uninstall", "DELETE DATA"])
        rows = {
            # Volumes alone, of either name, or containers of another folder prove nothing.
            "": False, "skye|/srv/other/releases/1/deploy/docker-compose.yml": False,
            f"skye|{self.root}/other/releases/1/deploy/docker-compose.yml": False,
            f"skye|{self.root}/releases/1/deploy/docker-compose.yml": True}
        volume = fake.replace("styrimp_pgdata", "skye_pgdata").replace("styrimp/pgdata", "skye/pgdata")
        head, _, rest = volume.partition('case "$*" in')
        self.assertTrue(rest)
        for row, proven in rows.items():
            with self.subTest(row):
                docker.write_text(head + 'case "$*" in\n *\'project"}}|{{.Label\'*) echo "' + row + '"; exit ;;\nesac\ncase "$*" in' + rest)
                self.calls.write_text("")
                if proven:
                    leftover = self.root / "skye.env.new"
                    leftover.write_text("UPDATE_GITHUB_TOKEN='x'")
                out = self.invoke(*delete, ok=proven, block="scoped")
                self.assertEqual("volume rm skye_pgdata" in self.calls.read_text(), proven)
                self.assertNotIn("volume rm styrimp", self.calls.read_text())
                self.assertIn("Live data erased" if proven else "nothing shows which volumes", out)
        self.assertFalse(leftover.exists())

    def test_an_empty_environment_file_proves_nothing(self):
        self.invoke(args=AUTO)
        self.env.write_text("")
        self.calls.write_text("")
        out = self.invoke("uninstall", ["--delete-data"], ["uninstall", "DELETE DATA"], ok=False, block="scoped")
        self.assertIn("nothing shows which volumes", out)
        self.assertNotIn("volume rm", self.calls.read_text())
        # With proof the containers go one by one. Compose could not read its settings.
        docker = self.bin / "docker"
        head, _, rest = docker.read_text().partition('case "$*" in')
        row = f"styrimp|{self.root}/releases/1/deploy/docker-compose.yml"
        docker.write_text(head + 'case "$*" in\n *\'project"}}|{{.Label\'*) echo "' + row + '"; exit ;;\n "ps -aq "*) echo 0123456789ab; exit ;;\nesac\ncase "$*" in' + rest)
        self.invoke("uninstall", ["--delete-data"], ["uninstall", "DELETE DATA"], block="scoped")
        self.assertIn("rm -f 0123456789ab", self.calls.read_text())
        self.assertNotIn(" down", self.calls.read_text())
        self.assertFalse(self.env.exists())

    def test_a_retry_never_touches_volumes_created_after_the_deletion(self):
        self.invoke(args=AUTO)
        self.env.unlink()
        leftover = self.root / "skye.env.new"
        leftover.write_text("UPDATE_GITHUB_TOKEN='x'")
        (self.root / ".deleting").write_text("deleting styrimp erased")
        self.calls.write_text("")
        self.invoke("uninstall", ["--delete-data"], ["uninstall", "DELETE DATA"], block="scoped")
        self.assertNotIn(" rm ", self.calls.read_text())
        self.assertFalse(leftover.exists())
        self.assertFalse(self.private.exists())

    def test_unproven_records_never_authorize_a_deletion(self):
        self.private.mkdir(parents=True)
        foreign = self.private / "foreign"
        foreign.touch()
        for marker in ("other product erased", "deleting other erased", "deleting styrimp erased later"):
            (self.root / ".deleting").write_text(marker)
            out = self.invoke("uninstall", ["--delete-data"], ["uninstall", "DELETE DATA"], ok=False)
            self.assertIn("Unexpected content", out)
            self.assertTrue(foreign.exists())
        (self.root / ".deleting").unlink()
        journal, update = self.private / "install-journal", self.root / "update"
        journal.mkdir()
        update.mkdir()
        (update / "foreign").touch()
        self.env.write_text("")
        self.invoke("uninstall", lines=["uninstall"])
        self.assertTrue((update / "foreign").exists() and self.env.exists())
        # A complete journal removes the empty settings, but still not somebody else's file.
        journal.mkdir()
        (journal / "phase").write_text("build")
        (journal / "exclude").write_text("[]")
        self.assertIn("did not create", self.invoke("uninstall", lines=["uninstall"]))
        self.assertTrue((update / "foreign").exists())
        self.assertFalse(self.env.exists())

    def test_an_interrupted_deletion_keeps_its_project(self):
        self.invoke(args=AUTO)
        (self.root / ".deleting").write_text("deleting skye")
        delete = ("uninstall", ["--delete-data"], ["uninstall", "DELETE DATA"])
        self.assertIn("belongs to project skye", self.invoke(*delete, ok=False, block="scoped"))
        self.env.unlink()
        docker = self.bin / "docker"
        docker.write_text(docker.read_text().replace("styrimp_pgdata", "skye_pgdata").replace("styrimp/pgdata", "skye/pgdata"))
        self.calls.write_text("")
        self.invoke(*delete, block="scoped")
        self.assertIn("volume rm skye_pgdata", self.calls.read_text())

    def test_conflicting_answers_and_fresh_layout(self):
        answers = self.base / "answers"
        base = answers.read_text()
        answers.write_text(base + "SKYE_HOSTNAME=other.example.test\n")
        self.assertIn("Conflicting values", self.invoke(args=AUTO, ok=False))
        self.assertFalse(self.root.exists())
        answers.write_text(base.replace("STYRIMP_", "SKYE_"))
        self.assertIn("Using internal TLS for labs", self.invoke(args=AUTO))
        self.assertNotIn("SKYE_", self.env.read_text())
        self.assertIn("POSTGRES_DB='styrimp'", self.env.read_text())
        self.assertIn("POSTGRES_USER='styrimp'", self.env.read_text())
        self.assertIn("--project-name styrimp", self.calls.read_text())
        for unit in self.units.iterdir():
            self.assertNotIn("skye", unit.read_text().lower())

    def test_uninstall(self):
        self.invoke(args=AUTO)
        for name in ("journal", "certificate-journal", "backup-journal", "settings-journal", "restore-journal"):
            journal = self.private / name
            journal.touch()
            self.invoke("uninstall", lines=["uninstall"], ok=False)
            journal.unlink()
        with (self.private / "lock").open() as lock:
            fcntl.flock(lock, fcntl.LOCK_EX)
            self.invoke("uninstall", lines=["uninstall"], ok=False)
        self.assertNotIn(" down", self.calls.read_text())
        backup = self.root / "backups" / "keep"
        backup.touch()
        self.invoke("uninstall", lines=["uninstall"])
        self.assertIn(" down", self.calls.read_text())
        self.assertNotIn("volume rm", self.calls.read_text())
        self.assertTrue(self.env.exists())
        self.assertFalse(any(self.units.iterdir()))
        self.invoke("uninstall")
        self.invoke("uninstall", ["--delete-data"], ["uninstall", "no"])
        self.assertTrue(self.env.exists())
        self.invoke("uninstall", ["--delete-data"], ["uninstall", "DELETE DATA"], block="foreign", ok=False)
        self.invoke("uninstall", ["--delete-data"], ["uninstall", "DELETE DATA"], block="scoped")
        self.assertIn("volume rm styrimp_pgdata", self.calls.read_text())
        self.assertNotIn("volume rm unrelated", self.calls.read_text())
        self.assertFalse(self.env.exists())
        self.assertTrue(backup.exists())
        self.invoke("uninstall")

    def test_retained_reinstall(self):
        private = self.source / "private-answers"
        shutil.copyfile(self.base / "answers", private)
        self.invoke(args=["--config", str(private), "--non-interactive"], block="build", ok=False)
        before = self.env.read_bytes()
        (self.root / "current").unlink()
        self.invoke("uninstall", lines=["uninstall"])
        (self.private / "units-installed").touch()
        for version in ("0.1.0", "0.1.2"):
            (self.source / "VERSION").write_text(version)
            out = self.invoke(ok=False)
            self.assertIn(version, out)
            self.assertIn("0.1.1", out)
            self.assertIn("update.sh", out)
        (self.source / "VERSION").write_text("0.1.1")
        self.invoke()
        self.assertEqual(before, self.env.read_bytes())
        self.assertIn("image inspect postgres:", self.calls.read_text())
        self.assertFalse((self.root / "current/private-answers").exists())
        self.assertFalse((self.private / "removed").exists())
        self.assertTrue((self.private / "units-installed").exists())
        self.assertIn("sync -f", self.calls.read_text())
        self.invoke("uninstall", lines=["uninstall"])
        self.invoke()
        self.assertEqual(before, self.env.read_bytes())
        out = self.invoke(ok=False)
        for word in ("0.1.1", "https://console.example.test", "status.sh", "uninstall.sh", "update.sh"):
            self.assertIn(word, out)
        self.assertNotIn("STYRIMP_HTTP_PORT", out)

    def test_legacy_and_interrupted_removal(self):
        release = self.root / "releases/0.1.1"
        (release / "deploy").mkdir(parents=True)
        shutil.copyfile(DEPLOY / "docker-compose.yml", release / "deploy/docker-compose.yml")
        (self.root / "current").symlink_to(release)
        (self.root / "certs").mkdir()
        self.invoke("uninstall", lines=["uninstall"])
        self.assertFalse(release.exists())
        self.invoke(args=AUTO)
        (self.root / ".deleting").touch()
        self.env.unlink()
        self.invoke("uninstall", ok=False)
        self.invoke("uninstall", ["--delete-data"], ["uninstall", "DELETE DATA"])
        self.assertFalse(self.private.exists())
        self.assertFalse((self.root / ".deleting").exists())

    def test_remove_after_start_without_config_or_link(self):
        self.invoke(args=AUTO, block="start", ok=False)
        self.env.unlink()
        (self.root / "current").unlink()
        out = self.invoke("uninstall", ["--delete-data"], ["uninstall", "DELETE DATA"])
        self.assertIn("Live data erased", out)
        self.assertFalse(self.private.exists())

    def test_foreign_release_is_untouched(self):
        release = self.root / "releases/1.2.3"
        (release / "deploy").mkdir(parents=True)
        (self.root / "current").symlink_to(release)
        (self.root / "certs").mkdir()
        key = self.root / "certs/tls.key"
        key.write_text("foreign")
        for content in (None, "image: unrelated:1"):
            if content:
                (release / "deploy/docker-compose.yml").write_text(content)
            self.invoke("uninstall", lines=["uninstall"], ok=False)
            self.invoke("uninstall", ["--delete-data"], ["uninstall", "DELETE DATA"], ok=False)
            self.assertTrue((self.root / "current").is_symlink())
            self.assertEqual(key.read_text(), "foreign")
            self.assertFalse(self.private.exists())

    def test_old_release_and_custom_commands(self):
        self.invoke(args=AUTO)
        (self.root / "current/deploy/installer.py").unlink()
        before = self.calls.read_text()
        out = self.invoke("uninstall", lines=["uninstall"], ok=False)
        self.assertEqual(before, self.calls.read_text())
        self.assertTrue(self.env.exists())
        for script in ("update.sh", "uninstall.sh --delete-data"):
            self.assertIn(f"sudo STYRIMP_INSTALL_ROOT={self.root} {self.source}/deploy/{script}", out)
        self.assertNotIn("sudo /", self.invoke(ok=False))

    def test_retained_docker_unavailable(self):
        self.invoke(args=AUTO)
        self.invoke("uninstall", lines=["uninstall"])
        before = self.env.read_bytes()
        self.invoke(args=AUTO, block="build", ok=False)
        journal = self.private / "install-journal"
        self.assertTrue((journal / "retained").is_file())
        (journal / "phase").write_text("Docker packages")
        out = self.invoke("uninstall", ["--delete-data"], ["uninstall", "DELETE DATA"], block="engine", ok=False)
        self.assertIn("Docker is unavailable", out)
        self.assertNotIn("Live data erased", out)
        self.assertEqual(before, self.env.read_bytes())
        out = self.invoke("uninstall", ["--delete-data"], ["uninstall", "DELETE DATA"], block="stuck", ok=False)
        self.assertNotIn("Live data erased", out)
        self.assertEqual(before, self.env.read_bytes())

    def test_incomplete_files_offline(self):
        release = self.root / "releases/0.1.1"
        (release / "deploy").mkdir(parents=True)
        shutil.copyfile(DEPLOY / "docker-compose.yml", release / "deploy/docker-compose.yml")
        (self.root / "current").symlink_to(release)
        out = self.invoke("uninstall", lines=["uninstall"], block="engine")
        self.assertIn("Volumes were not checked", out)
        self.assertNotIn("No live data found", out)

    def test_blank_token_enables_public_updates(self):
        out = self.invoke(lines=GUIDED + ["install"])
        for label in ("HTTP port", "Device changes", "Background jobs", "Release repository", "GitHub token",
                      "Encryption key", "Customer Portal client ID", "Partner Center tenant ID"):
            self.assertNotIn(label + " (", out)
        status = json.loads((self.root / "update/status.json").read_text())
        self.assertEqual((status["state"], status["connected"], status["tokenStored"]), ("ready", True, False))

    def test_clear_optional_fields(self):
        out = self.invoke(args=ADVANCED, lines=QUESTIONS + ["4", "none", "18", "none", "19", "none", "install"])
        self.assertIn("none clears it", out)
        self.assertIn("STYRIMP_EXTERNAL_HOSTNAME=''", self.env.read_text())
        self.assertIn("UPDATE_GITHUB_TOKEN=''", self.env.read_text())
        self.assertNotIn(KEY, self.env.read_text())

    def test_private_service_logs(self):
        answers = self.base / "answers"
        answers.write_text(answers.read_text().replace(SECRET, "beforefalseafter", 1))
        self.invoke(args=AUTO, block="failedstart", ok=False)
        for step in ("start", "readiness"):
            if step == "readiness":
                with (self.source / "deploy/lib.sh").open("a") as script:
                    script.write("\nwait_ready() { return 1; }\n")
                self.invoke(args=AUTO, ok=False)
            log = self.private / "failure-private.log"
            self.assertEqual(log.stat().st_mode & 0o777, 0o600)
            self.assertIn("error token", log.read_text())
            self.assertNotIn(SECRET, log.read_text())
            self.assertNotIn("before", log.read_text())
            self.assertNotIn("after", log.read_text())
            self.assertIn("migrate api web caddy", self.calls.read_text())

    def test_delete_temporary_configs(self):
        self.invoke(args=AUTO)
        remove = (".compose.Abc123", "styrimp.env.X7yz88", "styrimp.env.settings-new", "styrimp.env.new")
        keep = ("styrimp.env.261228", "styrimp.env.Backup", "styrimp.env.backup", "styrimp.env.abcdef", ".compose.abcdef", ".compose.extra", "styrimp.env.keep", "styrimp.env.abcdefg", "styrimp.env.settings-new.bak")
        for name in remove + keep:
            (self.root / name).touch()
        with (self.private / "lock").open() as lock:
            fcntl.flock(lock, fcntl.LOCK_EX)
            self.invoke("uninstall", ["--delete-data"], ["uninstall", "DELETE DATA"], ok=False)
            self.assertTrue(all((self.root / name).exists() for name in remove))
        out = self.invoke("uninstall", ["--delete-data"], ["uninstall", "DELETE DATA"])
        self.assertIn("styrimp.env.backup", out)
        self.assertIn("copy may contain secrets", out)
        self.assertFalse(any((self.root / name).exists() for name in remove))
        self.assertTrue(all((self.root / name).exists() for name in keep))

    def test_discard_first_docker_failure(self):
        # Never execute package setup, even if a test host has a package manager.
        (self.source / "deploy/install-docker.sh").write_text("install_docker() { return 7; }\n")
        offline = "missing,compose,engine"
        out = self.invoke(args=AUTO + ["--install-docker"], block=offline, ok=False)
        self.assertIn("Command exited 7", out)
        out = self.invoke("uninstall", ["--delete-data"], ["uninstall", "DELETE DATA"], block=offline)
        self.assertIn("Volumes were not checked", out)
        self.assertNotIn("Live data erased", out)
        self.assertFalse(self.env.exists())
        self.invoke(args=["--check"])

    def test_docker_removed_after_the_start_keeps_the_key(self):
        self.invoke(args=AUTO, block="failedstart", ok=False)
        before = self.env.read_bytes()
        (self.source / "deploy/install-docker.sh").write_text("install_docker() { return 7; }\n")
        offline = "missing,compose,engine"
        self.assertIn("Command exited 7", self.invoke(args=["--install-docker", "--non-interactive"], block=offline, ok=False))
        self.assertEqual((self.private / "install-journal/phase").read_text(), "start")
        out = self.invoke("uninstall", ["--delete-data"], ["uninstall", "DELETE DATA"], block=offline, ok=False)
        self.assertIn("Docker is unavailable", out)
        self.assertEqual(before, self.env.read_bytes())

    def test_new_installation_enables_the_timers(self):
        self.private.mkdir(parents=True)
        (self.private / "units-installed").touch()
        self.invoke(args=AUTO, block="failedstart", ok=False)
        self.assertFalse((self.private / "units-installed").exists())

    def test_only_unknown_certificates(self):
        (self.root / "certs").mkdir(parents=True)
        (self.root / "certs/tls.key").write_text("foreign")
        out = self.invoke(args=["--check"], ok=False)
        self.assertIn("Inspect the folder", out)
        self.assertNotIn("uninstall.sh", out)

    def test_missing_link_and_partial_release(self):
        self.invoke(args=AUTO)
        (self.root / "current").unlink()
        old = self.root / "releases/0.1.0.previous"
        old.mkdir()
        (old / "partial").touch()
        self.assertIn(str(old), self.invoke("uninstall", lines=["uninstall"]))
        self.assertFalse(old.exists())
        self.invoke(args=["--check"])

    def test_empty_directories_and_unproven_copy(self):
        (self.root / "certs").mkdir(parents=True)
        releases = self.root / "releases"
        releases.mkdir()
        self.invoke(args=["--check"])
        folder = releases / "0.1.1"
        folder.mkdir()
        for op, args in (("install", ["--check"]), ("uninstall", [])):
            out = self.invoke(op, args, ok=False)
            self.assertIn(str(folder), "".join(out.split()))
            self.assertIn("move it", " ".join(out.split()))
            self.assertTrue(folder.exists())

    def test_retained_bundle_hint(self):
        bundle = self.bundle()
        bundle.write_text("good")
        self.invoke(args=AUTO + ["--images", str(bundle)], block="network")
        before = self.env.read_bytes()
        for _ in range(2):
            self.assertIn("--images FILE", self.invoke("uninstall", lines=["uninstall"]))
        self.assertEqual(self.env.read_bytes(), before)
        self.invoke(args=["--images", str(bundle)], block="network")

    def test_removal_sweep(self):
        subprocess.run([sys.executable, "-B", str(DEPLOY / "tests/removal_sweep.py")],
                       check=True, timeout=60)

    def test_proxy_memory_and_retry(self):
        self.assertIn("attention", self.invoke(args=["--check"], block="network,proxy,reserved"))
        self.assertIn("passed     api.nuget.org", self.invoke(args=["--check"], block="retry"))
        self.assertIn("NuGet", self.invoke(args=["--check"], block="network", ok=False))

    def test_legacy_answers_and_bad_line(self):
        path = self.base / "answers"
        base = path.read_text()
        path.write_text(base + "EXTRA_FIELD=yes\n")
        self.assertIn("EXTRA_FIELD", self.invoke(args=AUTO, ok=False))
        path.write_text(base.split("\n", 1)[1])
        self.assertIn("STYRIMP_HOSTNAME", self.invoke(args=AUTO, ok=False))
        path.write_text(base.replace(PARTNER, CLIENT))
        self.assertIn("same client ID", self.invoke(args=AUTO))
        self.env.write_text(self.env.read_text() + "SETTING=true\n")
        for operation in ("status", "uninstall"):
            self.assertIn("KEY='value'", self.invoke(operation, ok=False))
        self.assertIn("Run sudo", self.invoke("status", block="root", ok=False))

    def test_staging_cleanup(self):
        self.private.mkdir(parents=True)
        for name in ("release-abc12345", "install-abc12345", "install-unrelated"):
            (self.private / name).mkdir()
        with (self.private / "lock").open("w") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX)
            self.invoke(args=AUTO, ok=False)
            self.assertTrue((self.private / "release-abc12345").exists())
        self.invoke(args=AUTO)
        self.assertFalse((self.private / "release-abc12345").exists())
        self.assertFalse((self.private / "install-abc12345").exists())
        self.assertTrue((self.private / "install-unrelated").exists())

    def test_edit_certificate_and_keep_current(self):
        from certificate_test import material
        pair = material(self.base)
        chain = self.base / "leaf.pem"
        chain.write_text(pair["chain"])
        lines = [GUIDED[0], "9443", "check again", "pem", str(chain), str(self.base / "test.key"), *GUIDED[2:]]
        out = self.invoke(block="port443", lines=lines + ["1", "wrong.example.test", "1", "console.example.test",
                                                         "3", "", "8", "", "install"])
        self.assertIn("does not cover wrong.example.test", out)
        self.assertIn("STYRIMP_HTTPS_PORT='9443'", self.env.read_text())
        self.assertIn("AZURE_AD_CLIENT_SECRET='" + SECRET + "'", self.env.read_text())

    def test_signal_waits_for_child(self):
        env = dict(PATH=f"{self.bin}:/usr/bin:/bin", STYRIMP_INSTALL_ROOT=str(self.root),
                   BLOCK="delayed", UNITS=str(self.units), CALLS=str(self.calls))
        with subprocess.Popen(["bash", self.source / "deploy/install.sh", *AUTO], cwd=self.base, env=env,
                              stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL) as child:
            for _ in range(200):
                if (self.base / "calls.started").exists():
                    break
                time.sleep(.025)
            child.terminate()
            try:
                for _ in range(100):
                    if (self.base / "calls.signal").exists():
                        break
                    time.sleep(.01)
                with (self.private / "lock").open() as lock:
                    with self.assertRaises(BlockingIOError):
                        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
            finally:
                child.wait(timeout=5)
            self.assertTrue((self.base / "calls.done").exists())
        before = self.env.read_bytes()
        self.assertIn("Resuming from build", self.invoke(args=AUTO))
        self.assertEqual(self.env.read_bytes(), before)

    def test_docker_package_umask(self):
        body = (DEPLOY / "install-docker.sh").read_text().split("  local os_id")[0]
        self.assertIn("umask 022", body)
        # Rocky, AlmaLinux and RHEL packages leave the service stopped, and install.sh calls only this function.
        self.assertRegex((DEPLOY / "install-docker.sh").read_text(), r"  esac\n  start_docker\n}")

    def test_docker_script_repeats_the_test_after_host_changes(self):
        tools = self.base / "docker-tools"
        tools.mkdir()
        calls = self.base / "docker-calls"
        def tool(name, body):
            (tools / name).write_text("#!/bin/sh\n" + body)
            (tools / name).chmod(0o755)
        tool("id", "echo 0\n")
        tool("systemctl", f'echo "systemctl $*" >> {calls}\nexit ${{SERVICE:-0}}\n')
        tool("docker", f'echo "docker $*" >> {calls}\nexit ${{CONTAINER:-0}}\n')
        for name in ("apt-get", "dnf"):
            tool(name, "exit 9\n")
        def script(**env):
            return subprocess.run([DEPLOY / "install-docker.sh"], text=True, capture_output=True, timeout=20,
                                  env={"PATH": f"{tools}:{os.environ['PATH']}", **env})
        for failure, text in (({"SERVICE": "1"}, "does not start here"), ({"CONTAINER": "1"}, "cannot start a test container")):
            refused = script(**failure)
            self.assertEqual(refused.returncode, 1)
            self.assertIn(text, refused.stderr)
            self.assertIn("nesting", refused.stderr)
        # The administrator changes the container settings and runs the same command again.
        calls.unlink()
        works = script()
        self.assertEqual(works.returncode, 0, works.stderr)
        self.assertIn("Docker works", works.stdout)
        self.assertIn("docker run --rm hello-world", calls.read_text())

    def test_uninstall_scope(self):
        self.invoke(args=AUTO)
        link = self.base / "link"
        link.symlink_to(self.root)
        for path in ("/", "", link, link / "nested", str(self.root) + "/.."):
            self.invoke("uninstall", ["--delete-data"], ["uninstall", "DELETE DATA"], root=path, ok=False)
        outside = self.base / "outside"
        outside.mkdir()
        (outside / "sentinel").touch()
        (self.root / "certs").rmdir()
        (self.root / "certs").symlink_to(outside)
        self.invoke("uninstall", ["--delete-data"], ["uninstall", "DELETE DATA"], ok=False)
        self.assertTrue((outside / "sentinel").exists())
        self.assertNotIn(" down", self.calls.read_text())


if __name__ == "__main__":
    unittest.main()
