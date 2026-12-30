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
# New questions stay in memory unless explicitly added here. Expiry dates belong to a secret that is typed again.
ALLOWED = {q.HOST, q.HTTPS, q.HTTP, q.EXTERNAL, q.CUSTOMER, q.MODE, q.CERT, q.PRIVATE, q.PFX,
           q.TENANT, q.CLIENT, q.PARTNER_TENANT, q.PARTNER, q.PORTAL,
           "DEVICES_PROVIDER_WRITES_ENABLED",
           "BACKGROUND_JOBS_ENABLED", "UPDATE_REPOSITORY"}


class Draft:
    def __init__(self, root, version=None):
        self.root = str(root)
        self.version = version
        self.path = DIRECTORY / (hashlib.sha256(self.root.encode()).hexdigest() + ".json")
        self.pending = self.path.with_name(self.path.name + ".new")
        self.answers = {}
        self.failed = False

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
        try:
            if self.path and self.exists():
                self.path.unlink(missing_ok=True)
                self.pending.unlink(missing_ok=True)
                certificate.sync(DIRECTORY)
        except OSError:
            print(f"Could not remove the saved answers in {DIRECTORY}. They hold no secrets.")
        self.answers.clear()

    def encode(self, answers, version=None):
        data = dict(root=self.root, version=version or self.version, answers=answers)
        # Detect damage even if a changed answer still parses as valid JSON.
        data["checksum"] = hashlib.sha256(json.dumps(data, sort_keys=True).encode()).hexdigest()
        return json.dumps(data, sort_keys=True).encode()

    def start(self, prepare):
        try:
            available = self.available(create=True)
        except OSError:
            available = False
        if not available:
            print("Starting fresh. Answers cannot be saved for this session.")
            self.path = None
            return
        if prepare:
            print("Setup saves the addresses for installation. No app credentials needed.")
        else:
            print("Setup saves each non-secret answer. You can interrupt setup and return later.")
            print("Enter secrets again on each run. Setup never saves secrets or their expiry dates in the draft.")
            print("Use --advanced for optional settings, including a custom encryption key or GitHub token.")
        if not os.path.lexists(self.path):
            return
        try:
            info = self.path.lstat()
            if (info.st_uid != OWNER or info.st_mode != (stat.S_IFREG | 0o600)
                    or info.st_nlink != 1 or info.st_size > 65536):
                raise ValueError
            raw = self.path.read_bytes()
            data = json.loads(raw)
            answers, version = data["answers"], data["version"]
            if (not isinstance(answers, dict) or q.HOST not in answers or not answers.keys() <= ALLOWED
                    or any(not isinstance(v, str) or not v.isprintable() or "'" in v for v in answers.values())
                    or raw != self.encode(answers, version)):
                raise ValueError
            saved = datetime.fromtimestamp(info.st_mtime, timezone.utc)
        except (OSError, ValueError, TypeError, KeyError, RecursionError, OverflowError):
            print("Earlier answers are unsafe or damaged. Starting fresh.")
            return
        print(f"Found earlier answers saved on {saved:%Y-%m-%d at %H:%M:%S UTC}.")
        print("Setup checks the saved values again. You can edit them at review.")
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
        # The copy follows the sign-in tenant. Only a deliberately different value is worth keeping.
        if self.answers.get(q.PARTNER_TENANT) == self.answers.get(q.TENANT):
            self.answers.pop(q.PARTNER_TENANT, None)
        if self.failed:
            return
        try:
            certificate.replace(self.path, self.encode(self.answers))
        except OSError:
            self.failed = True
            print("Answers cannot be saved. Check free disk space. You can continue, but after an interruption setup asks again.")
