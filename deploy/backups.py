#!/usr/bin/python3
"""The backup branch of the settings service. Only root can access the archives."""
from datetime import datetime, timezone
import fcntl
import json
import os
from pathlib import Path
import re
import shutil
import stat
import subprocess
import sys
import uuid
from zoneinfo import ZoneInfo

sys.path.insert(0, str(Path(__file__).resolve().parent))
from updater import install_root
from certificate import API_UID, claim, discard, replace, save, sync, unique

VIENNA = ZoneInfo("Europe/Vienna")
STAMP = "%Y%m%d-%H%M%S"
PREFIXES = ("styrimp", "skye")
FILES = ("db-{}.dump", "storage-{}.tar.gz", "env-{}.env", "client-secrets-{}.tar.gz")


def require(ok):
    if not ok:
        raise ValueError("Invalid backup settings")


def validate(values):
    require(isinstance(values, dict) and values.keys() == {"enabled", "time", "keep"})
    require(type(values["enabled"]) is bool and type(values["keep"]) is int and 1 <= values["keep"] <= 90)
    require(type(values["time"]) is str and re.fullmatch(r"(?:[01][0-9]|2[0-3]):[0-5][0-9]", values["time"]))


def parse(data):
    item = json.loads(data.decode("utf-8"), object_pairs_hook=unique)
    require(isinstance(item, dict) and item.keys() == {"requestId", "revision", "values"})
    for key in ("requestId", "revision"):
        require(type(item[key]) is str and str(uuid.UUID(item[key])) == item[key])
    if item["values"] is not None:
        validate(item["values"])
    return item


def due(now, values, *handled):
    local = now.astimezone(VIENNA)
    return (values["enabled"] and local.date().isoformat() > max(filter(None, handled), default="")
            and local.strftime("%H:%M") >= values["time"])


def identity(path):
    info = path.lstat()
    require(stat.S_ISREG(info.st_mode) and info.st_nlink == 1 and info.st_uid == os.geteuid()
            and info.st_size > 0 and not info.st_mode & 0o077)
    return [info.st_dev, info.st_ino, info.st_ctime_ns, info.st_size]


class Backups:
    def __init__(self, root, step=lambda phase: None):
        self.root, self.step = root, step
        self.private = root / ".updater"
        self.exchange = root / "update"
        self.inbox = self.exchange / "inbox"
        self.folder = root / "backups"
        self.folder.mkdir(mode=0o700, exist_ok=True)
        info = self.folder.lstat()
        require(stat.S_ISDIR(info.st_mode) and info.st_uid == os.geteuid() and not info.st_mode & 0o022)
        self.record = self.private / "backup-record.json"
        self.result = self.exchange / "backup-result.json"
        self.journal = self.private / "backup-journal"
        self.claimed = self.private / "backup-claim"
        self.busy = self.exchange / "backup-busy"
        self.state = json.loads(self.record.read_bytes(), object_pairs_hook=unique) if self.record.exists() else dict(
            revision=str(uuid.uuid4()), values=dict(enabled=False, time="03:00", keep=14),
            lastDay=None, skipDay=None, lastResult=None, lastRun=None, scheduled=[])
        validate(self.state["values"])

    def marker(self, stamp):
        return self.private / ("verified-" + stamp)

    def files(self, stamp, prefix="styrimp"):
        require(re.fullmatch(r"[0-9]{8}-[0-9]{6}", stamp))
        paths = [self.folder / (prefix + "-" + name.format(stamp)) for name in FILES]
        record = self.folder / f"{prefix}-access-{stamp}.json"
        if os.path.lexists(record):
            paths.append(record)
        return paths

    def checksums(self, stamp):
        # Releases up to 0.4.2 wrote none, so a missing file does not make a set incomplete.
        return self.folder / f"styrimp-checksums-{stamp}.sha256"

    def collision(self, stamp):
        return any(os.path.lexists(p) for prefix in PREFIXES for p in [*self.files(stamp, prefix), self.checksums(stamp)])

    def inventory(self):
        dumps = [(p.stem.split("-", 2)[2], prefix) for prefix in PREFIXES
                 for p in self.folder.glob(prefix + "-db-*.dump")]
        for stamp, prefix in sorted(dumps, reverse=True):
            try:
                paths = self.files(stamp, prefix)
                when = datetime.strptime(stamp, STAMP).replace(tzinfo=timezone.utc)
                parts = [identity(p) for p in paths if os.path.lexists(p)]
                marker = self.marker(stamp)
                verified = (len(parts) == len(paths) and marker.exists() and
                            json.loads(marker.read_bytes()) == parts)
                yield (stamp, prefix), dict(at=when.isoformat(), sizeBytes=sum(p[-1] for p in parts), verified=verified)
            except (OSError, ValueError):
                continue

    def finalize(self, stamp):
        # backup.sh has checked every archive. Only these exact inodes are ever eligible for removal.
        paths = self.files(stamp)
        if not paths[3].exists():  # First upgrade from a release without the credential volume.
            return
        parts = [identity(p) for p in paths]
        sync(self.folder)
        save(self.marker(stamp), parts)
        keep = int(os.environ.get("STYRIMP_BACKUP_KEEP", self.state["values"]["keep"]))
        require(keep >= 1)
        good = [key for key, row in self.inventory() if row["verified"]]
        for key, prefix in good[keep:]:
            if key == stamp:
                continue  # The transaction may still need this dump even after a clock correction.
            old = self.files(key, prefix)
            if [identity(p) for p in old] != json.loads(self.marker(key).read_bytes()):
                continue
            for path in reversed(old):
                path.unlink()
            if prefix == "styrimp":
                self.checksums(key).unlink(missing_ok=True)
            self.marker(key).unlink()
        sync(self.folder)
        sync(self.private)

    def space(self, rows):
        free = shutil.disk_usage(self.folder).free
        estimate = next((r["sizeBytes"] for r in rows if r["verified"]), 0)
        return dict(freeBytes=free, lowSpace=free < max(1 << 30, estimate * 2 + (512 << 20)))

    def publish(self):
        rows = [r for _, r in self.inventory()]
        self.state.update(backups=rows[:200], total=len(rows), **self.space(rows))
        # The public inventory may be regenerated or temporarily unavailable during an upgrade.
        # Keep the schedule and receipts independently in the root-only transaction directory.
        record = {k: self.state[k] for k in ("revision", "values", "lastDay", "skipDay", "lastResult", "lastRun", "scheduled")}
        if not self.record.exists() or json.loads(self.record.read_bytes()) != record:
            save(self.record, record)
        save(self.result, self.state, 0o640)

    def setup(self):
        source = self.root / "current/deploy"
        replace(self.private / "backups.py", (source / "backups.py").read_bytes(), 0o700)
        timer = "styrimp-settings.timer"
        subprocess.run(["install", "-m", "0644", str(source / timer), "/etc/systemd/system/" + timer], check=True)
        subprocess.run(["systemctl", "daemon-reload"], check=True)
        subprocess.run(["systemctl", "enable", "--now", timer], check=True)
        checks = "styrimp-updater.timer"
        first = not (self.private / "units-installed").exists()
        enabled = first or subprocess.run(["systemctl", "is-enabled", "--quiet", checks]).returncode == 0
        if enabled and not first:
            subprocess.run(["systemctl", "restart", checks], check=True)
        save(self.exchange / "checks.json", dict(enabled=enabled), 0o640)
        self.publish()

    def invoke(self, lock_fd, stamp):
        env = dict(os.environ, STYRIMP_IN_TRANSACTION="1", STYRIMP_BACKUP_STAMP=stamp)
        subprocess.run(["bash", str(self.private / "backup.sh")], env=env, pass_fds=(lock_fd,),
                       stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=True)

    def cleanup(self):
        if os.path.lexists(self.claimed):
            discard(self.claimed)
        self.journal.unlink(missing_ok=True)
        sync(self.private)
        self.busy.unlink(missing_ok=True)
        sync(self.exchange)

    def conflict(self):
        return any(os.path.lexists(self.inbox / name) for name in ("request.json", "certificate.json", "settings.json")) or any(
            (self.exchange / name).exists() for name in ("certificate-busy", "settings-busy"))

    def run(self, lock_fd, uid=API_UID):
        now = datetime.now(timezone.utc)
        recovering = self.journal.exists()
        if recovering:
            job = json.loads(self.journal.read_bytes())
        else:
            requested = os.path.lexists(self.inbox / "backup.json") or os.path.lexists(self.claimed)
            if requested:
                replace(self.busy, b"")
            try:
                item = claim(self.inbox, self.private, uid, name="backup", parser=parse, limit=4096, retain=True)
            except (ValueError, RecursionError):
                return self.cleanup()
            if item and item["revision"] != self.state["revision"]:
                return self.cleanup()
            # Other host work only delays a scheduled backup. The timer tries again every minute.
            if not item and (self.conflict() or not due(now, self.state["values"], self.state["lastDay"], self.state["skipDay"])):
                if self.busy.exists():
                    self.cleanup()
                return self.publish()
            job = dict(item=item, id=item["requestId"] if item else str(uuid.uuid4()),
                       stamp=now.strftime(STAMP), day=now.astimezone(VIENNA).date().isoformat())
            if not requested:
                replace(self.busy, b"")
            # An unrelated backup with the same timestamp must never count as this job.
            job["collision"] = self.collision(job["stamp"])
            save(self.journal, job)
            self.step("journal")
        item = job["item"]
        previous = self.state["lastResult" if item else "lastRun"]
        if previous and previous["requestId"] == job["id"]:
            self.publish()
            return self.cleanup()
        values = item and item["values"]
        if self.conflict():
            state = "busy"
        elif values:
            validate(values)
            # A new time that has already passed starts tomorrow. This is not a completed run.
            if not self.state["values"]["enabled"] or self.state["values"]["time"] != values["time"]:
                self.state["skipDay"] = job["day"] if due(now, values) else None
            self.state["values"] = values
            state = "saved"
        elif job["collision"]:
            state = "failed"
        elif recovering:
            # Never repeat a dump or retention following an uncertain process exit.
            state = "verified" if any(k == job["stamp"] and r["verified"] for (k, _), r in self.inventory()) else "interrupted"
        elif self.space([r for _, r in self.inventory()])["lowSpace"]:
            state = "space"
        else:
            try:
                self.invoke(lock_fd, job["stamp"])
                self.step("backup")
                state = "verified" if self.marker(job["stamp"]).exists() else "failed"
            except (OSError, subprocess.SubprocessError):
                state = "failed"
        result = dict(requestId=job["id"], state=state, at=datetime.now(timezone.utc).isoformat())
        if item:
            self.state.update(lastResult=result, revision=str(uuid.uuid4()))
        else:
            # Keep receipts across an API outage, independently of archive retention.
            self.state.update(scheduled=(self.state["scheduled"] + [result])[-200:], lastDay=job["day"])
        if not values:
            self.state["lastRun"] = result
        self.publish()
        self.step("result")
        self.cleanup()


def main():
    os.umask(0o077)
    root = install_root()
    args = sys.argv[1:]
    if args == ["init"]:
        Backups(root).setup()
    elif args == ["preflight"]:
        worker = Backups(root)
        if worker.collision(os.environ["STYRIMP_BACKUP_STAMP"]):
            sys.exit("A backup with this time already exists. Try again.")
        if worker.space([r for _, r in worker.inventory()])["lowSpace"]:
            sys.exit("There is too little disk space. Free some space before starting a backup.")
    elif args == ["finalize"]:
        Backups(root).finalize(os.environ["STYRIMP_BACKUP_STAMP"])
    else:
        require(not args)
        with (root / ".updater/lock").open("a") as lock:
            fcntl.flock(lock, fcntl.LOCK_EX)
            require(not any((root / ".updater" / name).exists() for name in ("journal", "certificate-journal", "settings-journal", "restore-journal")))
            Backups(root).run(lock.fileno())


if __name__ == "__main__":
    try:
        main()
    except Exception:
        sys.exit("Backup status could not be confirmed. Check the recovery instructions in INSTALL.md.")
