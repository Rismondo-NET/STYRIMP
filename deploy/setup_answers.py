"""Non-secret defaults for guided setup, separate from the installation journal."""
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import stat

import certificate
import questions as q

DIRECTORY = Path("/var/lib/styrimp-setup")
OWNER = 0
# New questions stay in memory unless explicitly added here.
ALLOWED = {q.HOST, q.HTTPS, q.HTTP, q.EXTERNAL, q.MODE, q.CERT, q.PRIVATE, q.PFX,
           q.TENANT, q.CLIENT, "PARTNER_CENTER_TENANT_ID", q.PARTNER, q.PORTAL,
           "AZURE_AD_CLIENT_SECRET_EXPIRY", "PARTNER_CENTER_CLIENT_SECRET_EXPIRY",
           "CUSTOMER_PORTAL_CLIENT_SECRET_EXPIRY", "DEVICES_PROVIDER_WRITES_ENABLED",
           "BACKGROUND_JOBS_ENABLED", "UPDATE_REPOSITORY"}


class Draft:
    def __init__(self, root, version=None):
        self.root = str(root)
        self.version = version
        self.path = DIRECTORY / (hashlib.sha256(self.root.encode()).hexdigest() + ".json")
        self.pending = self.path.with_name(self.path.name + ".new")
        self.answers = {}

    def available(self, create=False):
        if create and not os.path.lexists(DIRECTORY):
            DIRECTORY.mkdir(mode=0o700, exist_ok=True)
            certificate.sync(DIRECTORY.parent)
        try:
            info = DIRECTORY.lstat()
        except FileNotFoundError:
            return False
        if info.st_uid != OWNER or info.st_mode != (stat.S_IFDIR | 0o700):
            print(f"Cannot use {DIRECTORY}. Check that it is a root-owned directory with mode 0700.")
            return False
        return True

    def exists(self):
        return self.available() and any(os.path.lexists(p) for p in (self.path, self.pending))

    def discard(self):
        if self.path and self.exists():
            self.path.unlink(missing_ok=True)
            self.pending.unlink(missing_ok=True)
            certificate.sync(DIRECTORY)
        self.answers.clear()

    def encode(self, answers):
        data = dict(root=self.root, version=self.version, answers=answers)
        # Detect damage even if a changed answer still parses as valid JSON.
        data["checksum"] = hashlib.sha256(json.dumps(data, sort_keys=True).encode()).hexdigest()
        return json.dumps(data, sort_keys=True).encode()

    def start(self, prepare):
        if not self.available(create=True):
            print("Starting fresh. Answers cannot be saved for this session.")
            self.path = None
            return
        if prepare:
            print("Setup saves the addresses for installation. No app credentials needed.")
        else:
            print("Setup saves each non-secret answer. You can interrupt setup and return later.")
            print("Secrets are never saved. Enter them again on each run. A custom encryption key or")
            print("GitHub token goes in at the summary.")
        if not os.path.lexists(self.path):
            return
        try:
            info = self.path.lstat()
            if (info.st_uid != OWNER or info.st_mode != (stat.S_IFREG | 0o600)
                    or info.st_nlink != 1 or info.st_size > 65536):
                raise ValueError
            raw = self.path.read_bytes()
            answers = json.loads(raw)["answers"]
            if (not isinstance(answers, dict) or q.HOST not in answers or not answers.keys() <= ALLOWED
                    or any(not isinstance(v, str) or not v.isprintable() or "'" in v for v in answers.values())
                    or raw != self.encode(answers)):
                raise ValueError
            saved = datetime.fromtimestamp(info.st_mtime, timezone.utc)
        except (OSError, ValueError, TypeError, KeyError, RecursionError, OverflowError):
            print("Earlier answers are unsafe, damaged or from another version. Starting fresh.")
            return
        print(f"Found earlier answers saved on {saved:%Y-%m-%d at %H:%M:%S UTC}.")
        print("Press Enter at each question to keep the suggested value.")
        while True:
            choice = input("Press Enter to continue or type restart to start over: ").strip().lower()
            if not choice:
                self.answers = answers
                return
            if choice == "restart":
                self.discard()
                return

    def remember(self, key, value):
        if self.path is None or key not in ALLOWED:
            return
        self.answers[key] = value
        certificate.replace(self.path, self.encode(self.answers))
