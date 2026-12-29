#!/usr/bin/python3
"""Root side of General settings. No caller-supplied paths, commands or environment keys."""
import fcntl
import json
import os
from pathlib import Path
import re
import stat
import subprocess
import sys
import time
import uuid

# Isolated Python (-I) does not import siblings. Only use the installed root-owned directory.
sys.path.insert(0, str(Path(__file__).resolve().parent))
from updater import canonical, env_file, install_root, normalized
from certificate import API_UID, Installer, claim, discard, missing_name, resolves, replace, save, sync, unique

HOSTS = ("externalHostname", "customerHostname")
FIELDS = {"customerHostname": "STYRIMP_CUSTOMER_HOSTNAME", "externalHostname": "STYRIMP_EXTERNAL_HOSTNAME",
          "deviceChanges": "DEVICES_PROVIDER_WRITES_ENABLED", "backgroundJobs": "BACKGROUND_JOBS_ENABLED"}
LABEL = r"[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?"


def require(ok):
    if not ok:
        raise ValueError("Invalid general settings")


def validate(values):
    require(isinstance(values, dict) and values.keys() == FIELDS.keys())
    for field in HOSTS:
        name = values[field]
        require(type(name) is str and len(name) <= 253 and (not name or (
            re.fullmatch(rf"(?:{LABEL}\.)+{LABEL}", name) and not re.fullmatch(r"[0-9.]+", name))))
    require(type(values["deviceChanges"]) is bool and type(values["backgroundJobs"]) is bool)


def parse(data):
    item = json.loads(data.decode("utf-8"), object_pairs_hook=unique)
    require(isinstance(item, dict) and item.keys() ==
            {"requestId", "revision", "expected", "values", "confirmDeviceChanges"})
    for key in ("requestId", "revision"):
        require(type(item[key]) is str and str(uuid.UUID(item[key])) == item[key])
    old, new = item["expected"], item["values"]
    # A previous release can leave a journal without the optional name.
    if isinstance(old, dict) and isinstance(new, dict) and "customerHostname" not in old and "customerHostname" not in new:
        old["customerHostname"] = new["customerHostname"] = ""
    validate(old)
    validate(new)
    require(old != new and item["confirmDeviceChanges"] is (new["deviceChanges"] and not old["deviceChanges"]))
    return item


class Settings:
    def __init__(self, root, step=lambda phase: None):
        self.root, self.step = root, step
        self.private = root / ".updater"
        self.exchange = root / "update"
        self.env = env_file(root)
        self.temp = self.env.with_suffix(".env.settings-new")
        self.journal = self.private / "settings-journal"
        self.claimed = self.private / "settings-claim"
        self.busy = self.exchange / "settings-busy"
        self.recovery = self.exchange / "settings-recovery"
        self.result = self.exchange / "settings-result.json"

    def read(self):
        raw = {}
        for line in self.env.read_text().split("\n"):
            key, _, value = line.partition("=")
            if canonical(key) in FIELDS.values() or canonical(key) == "STYRIMP_HOSTNAME":
                require(key not in raw and re.fullmatch("'[^']*'", value))
                raw[key] = value[1:-1]
        raw = normalized(raw)
        values = {field: raw.get(FIELDS[field], "").lower() for field in HOSTS}
        for field, default in (("deviceChanges", "false"), ("backgroundJobs", "true")):
            value = raw.get(FIELDS[field], default)
            require(value in ("true", "false"))
            values[field] = value == "true"
        validate(values)
        return values, raw.get("STYRIMP_HOSTNAME", "").lower()

    def write(self, values):
        validate(values)
        lines = [line for line in self.env.read_text().split("\n") if canonical(line.partition("=")[0]) not in FIELDS.values()]
        if lines and not lines[-1]:
            lines.pop()
        for field, key in FIELDS.items():
            lines.append(f"{key}='{str(values[field]).lower()}'")
        owner = self.env.lstat()
        require(stat.S_ISREG(owner.st_mode) and owner.st_nlink == 1)
        try:
            fd = os.open(self.temp, os.O_CREAT | os.O_EXCL | os.O_WRONLY | os.O_NOFOLLOW, 0o600)
            with os.fdopen(fd, "wb") as stream:
                os.fchown(fd, owner.st_uid, owner.st_gid)
                stream.write(("\n".join(lines) + "\n").encode())
                stream.flush()
                os.fsync(fd)
            self.step("staged")
            os.replace(self.temp, self.env)
            sync(self.root)
        finally:
            self.temp.unlink(missing_ok=True)

    def publish(self, last):
        values, _ = self.read()
        # A fresh revision consumes the previous one, even for refusals and rollbacks.
        save(self.result, dict(revision=str(uuid.uuid4()), externalHostname=values["externalHostname"],
                               customerHostname=values["customerHostname"],
                               lastResult=last), 0o640)

    def invoke(self, action):
        subprocess.run(["bash", str(self.private / "settings-apply.sh"), action],
                       stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                       check=True, pass_fds=(self.lock_fd, self.work_fd))

    def apply(self, item, restore):
        old, new = item["expected"], item["values"]
        self.write(old if restore else new)
        self.step("restore-env" if restore else "env")
        proxy = any(old[k] != new[k] for k in HOSTS)
        api = any(old[k] != new[k] for k in ("deviceChanges", "backgroundJobs"))
        self.invoke("both" if proxy and api else "caddy" if proxy else "api")
        self.step("restore-ready" if restore else "ready")
        if proxy:
            # Going back must not depend on the address or certificate that failed.
            if new["customerHostname"] not in ("", old["customerHostname"]) and not restore:
                cert = Installer(self.root)
                # Same names as before the change. The external one can have its certificate elsewhere.
                cert.names = [cert.names[0], cert.customer]
                if cert.active() == "internal":
                    cert.internal_digest()
                else:
                    require(cert.confirmed(cert.saved(cert.active()), True))
            if (self.exchange / "certificate-host.json").exists():
                Installer(self.root).publish()
        self.step("restore-host" if restore else "host")

    def cleanup(self):
        if os.path.lexists(self.claimed):
            discard(self.claimed)
        self.journal.unlink(missing_ok=True)
        sync(self.private)
        self.recovery.unlink(missing_ok=True)
        self.busy.unlink(missing_ok=True)
        sync(self.exchange)

    def finish(self, item, state):
        self.publish(dict(requestId=item["requestId"], state=state))
        self.step("result")
        self.cleanup()

    def rollback(self, item):
        replace(self.recovery, b"")
        self.step("restore")
        self.apply(item, True)
        self.finish(item, "restored")

    def run(self, lock_fd, uid=API_UID):
        self.lock_fd = lock_fd
        # A power cut can leave the restricted replacement containing other host secrets.
        self.temp.unlink(missing_ok=True)
        inbox = self.exchange / "inbox"
        if not (self.journal.exists() or os.path.lexists(self.claimed) or
                os.path.lexists(inbox / "settings.json") or os.path.lexists(inbox / "settings.tmp")):
            self.cleanup()
            return
        replace(self.busy, b"")
        self.step("busy")
        status = json.loads(self.result.read_bytes())
        recovering = self.journal.exists()
        if recovering:
            item = parse(self.journal.read_bytes())
        else:
            try:
                item = claim(inbox, self.private, uid, name="settings", parser=parse, limit=4096, retain=True)
            except (ValueError, RecursionError):
                self.cleanup()
                return
            self.step("claim")
        if not item or item["revision"] != status["revision"]:
            # Includes a crash after a durable result, before journal removal.
            self.cleanup()
            return
        with (self.exchange / "work.lock").open("rb") as work:
            self.work_fd = work.fileno()
            # Allow the publishing HTTP request to release its shared work lease.
            for attempt in range(51):
                try:
                    fcntl.flock(work, fcntl.LOCK_EX | fcntl.LOCK_NB)
                    break
                except BlockingIOError:
                    if attempt == 50:
                        if recovering:
                            raise
                        return self.finish(item, "busy")
                    time.sleep(0.1)
            if recovering:
                return self.rollback(item)
            current, hostname = self.read()
            target = item["values"]
            names = [name for name in (hostname, *(target[k] for k in HOSTS)) if name]
            if current != item["expected"] or len(set(names)) != len(names):
                return self.finish(item, "changed")
            customer = target["customerHostname"]
            if customer and customer != current["customerHostname"]:
                if not resolves(customer):
                    return self.finish(item, "customerDns")
                # The external name can end at Microsoft's proxy with a certificate of its own.
                try:
                    cert = Installer(self.root)
                    slot = cert.active()
                    if slot != "internal" and missing_name(cert.files(slot)[0].read_bytes(), [hostname, customer]):
                        return self.finish(item, "certificate")
                except (OSError, ValueError, subprocess.SubprocessError):
                    return self.finish(item, "certificate")
            if any(os.path.lexists(inbox / name) for name in ("request.json", "certificate.json")) or (
                    self.exchange / "certificate-busy").exists():
                return self.finish(item, "busy")
            try:
                self.invoke("drain")
            except subprocess.CalledProcessError:
                return self.finish(item, "busy")
            self.step("drain")
            save(self.journal, item)
            self.step("journal")
            discard(self.claimed)
            try:
                self.apply(item, False)
            except (OSError, ValueError, subprocess.SubprocessError):
                return self.rollback(item)
            self.finish(item, "applied")


def main():
    os.umask(0o077)
    root = install_root()
    settings = Settings(root)
    if sys.argv[1:] in (["init"], ["publish"]):
        # Called with the installation lock after install, upgrade or SSH recovery.
        require(not settings.journal.exists())
        settings.temp.unlink(missing_ok=True)
        last = json.loads(settings.result.read_bytes())["lastResult"] if settings.result.exists() else None
        # Older updaters copy and invoke this file during post-commit refresh.
        # Bootstrap the added timer and helper here so the first console upgrade works too.
        if sys.argv[1:] == ["init"]:
            subprocess.run([sys.executable, "-I", str(root / "current/deploy/backups.py"), "init"], check=True)
        settings.publish(last)
        return
    require(len(sys.argv) == 1)
    with (settings.private / "lock").open("a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        require(not any((settings.private / name).exists() for name in ("journal", "certificate-journal", "restore-journal")))
        if not (settings.private / "backup-journal").exists():
            settings.run(lock.fileno())


if __name__ == "__main__":
    try:
        main()
    except Exception:
        sys.exit("General settings could not be confirmed. Check the recovery instructions in INSTALL.md.")
