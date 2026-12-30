#!/usr/bin/env python3
"""An exported variable must not override styrimp.env when the scripts call Docker Compose. Uses a fake Docker CLI."""

import json
import os
import shutil
import sys
from unittest.mock import patch
from pathlib import Path
import subprocess
import tempfile
import unittest

LIB = Path(__file__).resolve().parents[1] / "lib.sh"


sys.path.insert(0, str(LIB.parent))
import updater


class ComposeEnvironmentTests(unittest.TestCase):
    def test_default_roots_and_conflicting_aliases(self):
        with tempfile.TemporaryDirectory() as folder, patch.dict(os.environ, {}, clear=True):
            base = Path(folder)
            old, new = base / "skye", base / "styrimp"
            lib = LIB.read_text().replace("/opt/", folder + "/")

            def detect(**env):
                return subprocess.run(["bash", "-eu", "-c", lib + '\necho "$STYRIMP_ENV_FILE"'],
                                      capture_output=True, text=True, env=env)

            self.assertEqual(updater.install_root(base), new)
            self.assertEqual(detect().stdout.strip(), str(new / "styrimp.env"))
            journal = old / ".updater/install-journal"
            journal.mkdir(parents=True)
            (journal / "skye.env").touch()
            self.assertEqual(updater.install_root(base), old)
            self.assertEqual(detect().stdout.strip(), str(old / "skye.env"))
            new.mkdir()
            (new / "styrimp.env").touch()
            with self.assertRaises(SystemExit):
                updater.install_root(base)
            self.assertNotEqual(detect().returncode, 0)
            self.assertEqual(detect(STYRIMP_INSTALL_ROOT=folder).returncode, 0)
            conflict = dict(STYRIMP_INSTALL_ROOT=str(new), SKYE_INSTALL_ROOT=str(old))
            self.assertNotEqual(detect(**conflict).returncode, 0)
            with patch.dict(os.environ, conflict), self.assertRaises(SystemExit):
                updater.install_root(base)
            for key in ("PFX_PASS", "BACKUP_KEEP"):
                result = subprocess.run(["bash", "-eu", "-c", lib + "\nhost_alias " + key],
                                        env={"STYRIMP_INSTALL_ROOT": folder, "SKYE_" + key: "secret-one",
                                             "STYRIMP_" + key: "secret-two"}, capture_output=True)
                self.assertNotEqual(result.returncode, 0)
                self.assertNotIn(b"secret-", result.stderr)

    def test_compose_renders_old_driver_and_new_driver(self):
        cli = [shutil.which("docker-compose")] if shutil.which("docker-compose") else ["docker", "compose"]
        if not shutil.which(cli[0]) or subprocess.run([*cli, "version"], capture_output=True).returncode:
            self.skipTest("Compose is unavailable")
        env = {key: "fixture" for key in ("POSTGRES_PASSWORD", "AUTH_SECRET", "AZURE_AD_CLIENT_ID",
               "AZURE_AD_TENANT_ID", "AZURE_AD_CLIENT_SECRET", "PARTNER_CENTER_TENANT_ID",
               "PARTNER_CENTER_CLIENT_ID", "PARTNER_CENTER_CLIENT_SECRET", "CLIENT_SECRETS_ENCRYPTION_KEY")}
        env.update(PATH=os.environ["PATH"], HOME=str(Path.home()))
        for project, repo, version in (("skye", "skye", "update-trial"), ("skye", "skye", "0.3.0"),
                                       ("skye", "styrimp", "update-trial"), ("skye", "styrimp", "0.4.0"),
                                       ("styrimp", "styrimp", "update-trial"), ("styrimp", "styrimp", "0.4.21")):
            prefix = project.upper()
            values = {**env, "POSTGRES_DB": project, "POSTGRES_USER": project,
                      prefix + "_HOSTNAME": "console.example.test", prefix + "_INSTALL_ROOT": "/fixture",
                      prefix + "_PUBLIC_URL": "https://console.example.test", prefix + "_HTTPS_PORT": "9443",
                      prefix + "_VERSION": "0.3.0", repo.upper() + "_VERSION": version}
            trial = ["-f", LIB.parent / "update-trial.yml"] if version == "update-trial" else []
            result = subprocess.check_output([*cli, "-p", project, "-f", LIB.parent / "docker-compose.yml",
                                              *trial, "config", "--format", "json"], env=values)
            config = json.loads(result)
            services = config["services"]
            for name in ("api", "migrate", "web"):
                self.assertEqual(services[name]["image"], f"{repo}-{'web' if name == 'web' else 'api'}:{version}")
            for prefix in ("AZURE_AD", "PARTNER_CENTER", "CUSTOMER_PORTAL"):
                self.assertEqual(services["api"]["environment"][prefix + "_CLIENT_SECRET_EXPIRY"], "")
            for name in ("api", "migrate"):
                self.assertEqual(services[name]["environment"]["STYRIMP_VERSION"], version)
                self.assertNotIn("STYRIMP_STAGED_RESTORE", services[name]["environment"])
            self.assertEqual(services["api"]["depends_on"]["migrate"]["condition"], "service_completed_successfully")
            self.assertIn("api", services["web"]["depends_on"])
            self.assertEqual(services["api"]["environment"]["STYRIMP_PUBLIC_URL"], "https://console.example.test")
            self.assertEqual(services["caddy"]["environment"]["STYRIMP_HOSTNAME"], "console.example.test")
            self.assertEqual(services["caddy"]["environment"]["STYRIMP_HTTPS_PORT"], "9443")
            self.assertEqual(config["volumes"]["pgdata"]["name"], project + "_pgdata")
            self.assertEqual(config["networks"]["default"]["name"], project + "_default")
            self.assertEqual(services["postgres"]["environment"]["POSTGRES_DB"], project)
            self.assertIn("/fixture/update", [v["source"] for v in services["api"]["volumes"]])

        for app, secret in (("", ""), ("customer", ""), ("", "private"), ("customer", "private")):
            values.update(CUSTOMER_PORTAL_CLIENT_ID=app, CUSTOMER_PORTAL_CLIENT_SECRET=secret,
                          CUSTOMER_PORTAL_CLIENT_SECRET_EXPIRY="31.12.2032")
            result = subprocess.check_output([*cli, "-p", project, "-f", LIB.parent / "docker-compose.yml",
                                              "config", "--format", "json"], env=values)
            services = json.loads(result)["services"]
            self.assertEqual(services["api"]["environment"]["CUSTOMER_PORTAL_CLIENT_SECRET_EXPIRY"], "31.12.2032")
            self.assertEqual(services["api"]["environment"]["CustomerPortal__ClientId"], app if secret else "")
            self.assertEqual(services["api"]["environment"]["CustomerPortal__ClientSecret"], secret)
            self.assertEqual(services["web"]["environment"]["CUSTOMER_PORTAL_CLIENT_SECRET"], secret)
            for service in services.keys() - {"web"}:
                self.assertNotIn("CUSTOMER_PORTAL_CLIENT_SECRET", services[service].get("environment", {}))

    def test_exported_settings_do_not_reach_compose(self):
        with tempfile.TemporaryDirectory() as folder:
            docker = Path(folder) / "docker"
            docker.write_text('#!/bin/sh\ntest -z "$PARTNER_CENTER_TENANT_ID$AZURE_AD_TENANT_ID$AZURE_AD_CLIENT_ID$AZURE_AD_CLIENT_SECRET_EXPIRY$PARTNER_CENTER_CLIENT_SECRET_EXPIRY$CUSTOMER_PORTAL_CLIENT_SECRET_EXPIRY" || exit 1\necho "value=${DEVICES_PROVIDER_WRITES_ENABLED-unset},${BACKGROUND_JOBS_ENABLED-unset} args=$*"\n')
            docker.chmod(0o755)
            environment = {**os.environ, "STYRIMP_INSTALL_ROOT": folder, "PATH": f"{folder}:{os.environ['PATH']}", "DEVICES_PROVIDER_WRITES_ENABLED": "true", "BACKGROUND_JOBS_ENABLED": "true"}
            environment.update(PARTNER_CENTER_TENANT_ID="foreign", AZURE_AD_TENANT_ID="foreign", AZURE_AD_CLIENT_ID="foreign")
            for prefix in ("AZURE_AD", "PARTNER_CENTER", "CUSTOMER_PORTAL"):
                environment[prefix + "_CLIENT_SECRET_EXPIRY"] = "31.12.2032"
            result = subprocess.run(["bash", "-c", '. "$1"; compose_in /release ps', "test", str(LIB)],
                                    env=environment, capture_output=True, text=True, check=True)
        self.assertIn("value=unset,unset", result.stdout)
        self.assertIn("compose --project-name", result.stdout)


if __name__ == "__main__":
    unittest.main()
