#!/usr/bin/python3
"""Root side of the platform update protocol. No network or Docker access in the API."""
import contextlib
import datetime
import email.utils
import fcntl
import gzip
import hashlib
import http.client
import json
import os
from pathlib import Path
import re
import shutil
import stat
import subprocess
import sys
import tarfile
import time
from urllib.parse import urlsplit

API_UID = 1654  # Checked at image build time.
API = "api.github.com"
ASSETS = {"release-assets.githubusercontent.com", "objects.githubusercontent.com"}
REPOSITORY = r"[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9_][A-Za-z0-9_.-]{0,99}"
TOKEN = r"[A-Za-z0-9_]{1,512}"
NUMBER = r"(?:0|[1-9][0-9]{0,8})"
VERSION = rf"{NUMBER}\.{NUMBER}\.{NUMBER}"
INSTALLED = VERSION + r"(?:-dev\.[0-9a-f]{7,40})?"
STAFF_MINIMUM = "0.4.19"
STAFF_CUTOVER = "0.4.21"
ARCHIVE_LIMIT = 512 << 20
TREE_LIMIT = 1 << 30
MAX_FILES = 25000


# Older console drivers copy updater.py by name. Keep layout discovery here
# so the first refresh needs no additional installed module.
def canonical(key):
    return "STYRIMP_" + key[5:] if key.startswith("SKYE_") else key


def normalized(fields):
    return {canonical(k): v for k, v in fields.items() if k == canonical(k) or canonical(k) not in fields}


def install_root(base=Path("/opt")):
    current, old = os.getenv("STYRIMP_INSTALL_ROOT"), os.getenv("SKYE_INSTALL_ROOT")
    if current is not None and old is not None and current != old:
        sys.exit("Conflicting installation roots. Set only STYRIMP_INSTALL_ROOT.")
    if current is not None or old is not None:
        return Path(current if current is not None else old)
    roots = [base / name for name in ("skye", "styrimp")
             if any(os.path.lexists(base / name / item) for item in
                    ("skye.env", "styrimp.env", ".updater/install-journal", "current", ".deleting"))]
    if len(roots) > 1:
        sys.exit("Two installations found. Set STYRIMP_INSTALL_ROOT explicitly.")
    return roots[0] if roots else base / "styrimp"


def env_file(root):
    legacy = root / "skye.env"
    if os.path.lexists(legacy) or os.path.lexists(root / ".updater/install-journal/skye.env"):
        return legacy
    return root / "styrimp.env"


class Failure(Exception):
    def __init__(self, cause, retry=None):
        self.cause, self.retry = cause, retry


def require(condition, cause="invalid"):
    if not condition:
        raise Failure(cause)


def newer(version, installed):
    if not re.fullmatch(VERSION, version) or not re.fullmatch(INSTALLED, installed):
        return False
    base = installed.split("-")[0]
    return (tuple(map(int, version.split("."))) > tuple(map(int, base.split(".")))
            or version == base and base != installed)


def utc(epoch=None):
    return datetime.datetime.fromtimestamp(epoch or time.time(), datetime.timezone.utc).isoformat()


def fsync_dir(path):
    fd = os.open(path, os.O_DIRECTORY)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


def save(path, data, mode=0o600, *, sync_directory=True):
    tmp = path.with_suffix(".tmp")
    with tmp.open("w") as stream:
        os.fchmod(stream.fileno(), mode)
        json.dump(data, stream, allow_nan=False)
        stream.flush()
        os.fsync(stream.fileno())
    os.replace(tmp, path)
    if sync_directory:
        fsync_dir(path.parent)


def unique(pairs):
    require(len(pairs) == len(dict(pairs)))
    return dict(pairs)


def valid_id(value):
    return type(value) is int and 0 < value <= 9007199254740991


def parse_request(data):
    try:
        request = json.loads(data.decode("utf-8"), object_pairs_hook=unique)
        require(isinstance(request, dict))
        action = request.get("action")
        require(action in ("check", "prepare", "install", "cancel", "source", "schedule"))
        require(re.fullmatch("[0-9a-f]{32}", request.get("id", "")))
        fields = {"id", "action"}
        if action == "source":
            # An empty token restores anonymous access.
            fields.add("token")
            require(request.get("token") == "" or re.fullmatch(TOKEN, request.get("token", "")))
        elif action == "schedule":
            fields.add("enabled")
            require(type(request.get("enabled")) is bool)
        elif action != "check":
            fields.update(("version", "releaseId"))
            require(re.fullmatch(VERSION, request.get("version", "")))
            require(valid_id(request.get("releaseId")))
        require(request.keys() == fields)
        return request
    except (ValueError, TypeError, RecursionError):
        raise Failure("invalid") from None


def claim(inbox, private, uid=API_UID):
    """Atomic rename out of the writable directory. Recover the claim after a crash."""
    path = private / "claimed"
    if not os.path.lexists(path):
        fd = os.open(inbox, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
        try:
            parent = os.fstat(fd)
            require(parent.st_uid == uid and parent.st_mode & 0o077 == 0)
            try:
                os.rename("request.json", path, src_dir_fd=fd)
            except FileNotFoundError:
                return None
            os.fsync(fd)
            fsync_dir(private)
        finally:
            os.close(fd)
    try:
        require(stat.S_ISREG(path.lstat().st_mode))
        with os.fdopen(os.open(path, os.O_RDONLY | os.O_NONBLOCK | os.O_NOFOLLOW), "rb") as stream:
            info = os.fstat(stream.fileno())
            require(stat.S_ISREG(info.st_mode) and info.st_nlink == 1 and info.st_uid == uid
                    and stat.S_IMODE(info.st_mode) == 0o600 and info.st_size <= 4096)
            data = stream.read(4097)
            require(len(data) == info.st_size)
            return parse_request(data)
    except Failure:
        if stat.S_ISDIR(path.lstat().st_mode):
            shutil.rmtree(path)
        else:
            path.unlink()
        raise


def notes(text):
    encoded = text.encode("utf-8", errors="replace")
    return dict(notes=encoded[:16384].decode("utf-8", errors="ignore"), notesTruncated=len(encoded) > 16384)


def candidate(release, token=""):
    version = release.get("tag_name", "")
    if (not isinstance(version, str) or not re.fullmatch("v" + VERSION, version)
            or release.get("draft") is not False or release.get("prerelease") is not False
            or not valid_id(release.get("id"))):
        return None
    version = version[1:]
    items = release.get("assets", [])
    if len(items) != 2 or any(a.get("state") != "uploaded" or not valid_id(a.get("id"))
                              or not valid_id(a.get("size")) for a in items):
        return None
    assets = {a["name"]: a for a in items}
    name = f"styrimp-{version}.tgz"
    if name not in assets:
        name = f"styrimp-{version}.tar.gz"
    if set(assets) != {name, name + ".sha256"}:
        return None
    asset, checksum = assets[name], assets[name + ".sha256"]
    digest = asset.get("digest") or ""
    if (not re.fullmatch("sha256:[0-9a-f]{64}", digest) or asset["size"] > ARCHIVE_LIMIT
            or checksum["size"] > 4096 or checksum["id"] == asset["id"]):
        return None
    body = release.get("body") or ""
    if token:
        body = body.replace(token, "[redacted]")
    return dict(version=version, releaseId=release["id"], filename=name, **notes(body),
                size=asset["size"], digest=digest[7:], asset=asset["id"],
                checksum=checksum["id"], checksumSize=checksum["size"])


def retry_time(headers):
    now = time.time()
    value = headers.get("Retry-After", "")
    try:
        retry = now + int(value) if value.isdecimal() else (
            email.utils.parsedate_to_datetime(value).timestamp() if value
            else int(headers.get("X-RateLimit-Reset", "0")))
    except (ValueError, TypeError, OverflowError):
        retry = 0
    return max(now + 60, min(retry, now + 86400))


class GitHub:
    def __init__(self, repo, token):
        require(re.fullmatch(REPOSITORY, repo) and (token == "" or re.fullmatch(TOKEN, token)), "source")
        self.repo, self.token = repo, token
        self.progress = None

    def get(self, path, limit, output=None):
        asset = path.startswith("/releases/assets/")
        host, target = API, f"/repos/{self.repo}{path}"
        deadline = time.monotonic() + (180 if asset else 15)
        for hop in range(4):
            headers = {"User-Agent": "STYRIMP-updater"}
            if hop == 0:
                if self.token:
                    headers["Authorization"] = "Bearer " + self.token
                headers.update({"Accept": "application/octet-stream" if asset else "application/vnd.github+json",
                                "X-GitHub-Api-Version": "2022-11-28"})
            connection = http.client.HTTPSConnection(host, timeout=15)
            try:
                connection.request("GET", target, headers=headers)
                response = connection.getresponse()
                if response.status == 429 or response.status == 403 and (
                        response.getheader("X-RateLimit-Remaining") == "0" or response.getheader("Retry-After")):
                    raise Failure("limited", retry_time(response.headers))
                if asset and response.status in (301, 302, 303, 307, 308):
                    url = urlsplit(response.getheader("Location", ""))
                    require(url.scheme == "https" and url.netloc in ASSETS and not url.fragment
                            and (not self.token or self.token not in url.geturl()), "source")
                    host = url.netloc
                    target = url.path + ("?" + url.query if url.query else "")
                    continue
                # A single missing release says nothing about access to the repository.
                if hop == 0 and (response.status == 401
                                 or path.startswith("/releases?") and response.status in (403, 404)):
                    raise Failure("access" if self.token else "repository")
                require(response.status == 200, "source")
                if asset and response.length is not None:
                    require(response.length == limit, "digest")
                data, size, digest = bytearray(), 0, hashlib.sha256()
                next_report = 0
                while True:
                    require(time.monotonic() < deadline, "source")
                    chunk = response.read1(min(65536, limit - size + 1))
                    if not chunk:
                        break
                    size += len(chunk)
                    require(size <= limit, "digest" if asset else "source")
                    if output is None:
                        data.extend(chunk)
                    else:
                        output.write(chunk)
                        digest.update(chunk)
                        if self.progress and time.monotonic() >= next_report:
                            next_report = time.monotonic() + 1
                            with contextlib.suppress(Exception):
                                self.progress(size, limit)
                require(not asset or size == limit, "digest")
                return digest.hexdigest() if output is not None else bytes(data)
            finally:
                connection.close()
        raise Failure("source")

    def metadata(self, path):
        return json.loads(self.get(path, 8 << 20))

    def latest(self, installed):
        require(re.fullmatch(INSTALLED, installed), "version")
        # A refreshed helper on an older installation can read both archive names.
        # It must still offer the preparation release before the sign-in change.
        needs_preparation = newer(STAFF_MINIMUM, installed)
        best = None
        for page in range(1, 6):
            releases = self.metadata(f"/releases?per_page=100&page={page}")
            require(isinstance(releases, list) and len(releases) <= 100, "source")
            for release in releases:
                item = candidate(release, self.token)
                if item and needs_preparation and not newer(STAFF_CUTOVER, item["version"]):
                    continue
                if item and newer(item["version"], best["version"] if best else installed):
                    best = item
            if len(releases) < 100:
                return best
        raise Failure("source")

    def download(self, item, path):
        actual = candidate(self.metadata("/releases/" + str(item["releaseId"])))
        require(actual and all(actual[k] == v for k, v in item.items() if k not in ("notes", "notesTruncated")), "changed")
        checksum = self.get("/releases/assets/" + str(item["checksum"]), item["checksumSize"])
        expected = f'{item["digest"]}  {actual["filename"]}'.encode()
        require(checksum.rstrip(b"\r\n") == expected, "digest")
        with path.open("wb") as stream:
            digest = self.get("/releases/assets/" + str(item["asset"]), item["size"], stream)
            require(digest == item["digest"], "digest")
            stream.flush()
            os.fsync(stream.fileno())


class BoundedTar:
    """Bound even extension records (PAX, long names) read internally by tarfile."""
    def __init__(self, stream):
        self.stream, self.remaining = stream, TREE_LIMIT + (32 << 20)

    def read(self, size):
        require(0 <= size <= min(1 << 20, self.remaining), "archive")
        chunk = self.stream.read(size)
        self.remaining -= len(chunk)
        return chunk


def unpack(path, directory, version):
    require(re.fullmatch(VERSION, version), "archive")
    root = "styrimp-" + version
    size, seen = 0, set()
    directory.mkdir(mode=0o700)
    try:
        with gzip.open(path) as raw, tarfile.open(fileobj=BoundedTar(raw), mode="r|") as archive:
            for entry in archive:
                parts = entry.name.split("/")
                require(parts[0] == root and len(parts) <= 64 and len(entry.name) <= 1024
                        and not any(p in ("", ".", "..") or "\\" in p for p in parts)
                        and entry.name not in seen and len(seen) < MAX_FILES
                        and entry.mode & 0o6000 == 0 and entry.size >= 0
                        and entry.type in (tarfile.DIRTYPE, tarfile.REGTYPE, tarfile.AREGTYPE)
                        and not entry.sparse, "archive")
                seen.add(entry.name)
                size += entry.size
                require(size <= TREE_LIMIT, "archive")
                target = directory.joinpath(*parts)
                if entry.isdir():
                    require(entry.size == 0, "archive")
                    target.mkdir(parents=True, exist_ok=True)
                else:
                    target.parent.mkdir(parents=True, exist_ok=True)
                    with archive.extractfile(entry) as src, target.open("xb") as dst:
                        shutil.copyfileobj(src, dst, 65536)
                    target.chmod(0o700 if entry.mode & 0o111 else 0o600)
        tree = directory / root
        require((tree / "VERSION").stat().st_size <= 64
                and (tree / "VERSION").read_bytes().rstrip(b"\r\n") == version.encode()
                and all((tree / "deploy" / filename).is_file() for filename in (
                    "update.sh", "update-steps.sh", "update-trial.yml", "lib.sh", "backup.sh", "restore.sh",
                    "updater.py", "styrimp-updater.service", "styrimp-updater.timer", "styrimp-updater.path",
                    "certificate.py", "certificate-reload.sh", "caddy-tls.sh", "Caddyfile",
                    "styrimp-certificate.path", "styrimp-certificate.service", "docker-compose.yml",
                    "backups.py", "styrimp-settings.timer", "settings.py", "settings-apply.sh", "styrimp-settings.path", "styrimp-settings.service")), "archive")
        return tree
    except (OSError, EOFError, ValueError, tarfile.TarError):
        raise Failure("archive") from None


def settings(root):
    values = {}
    for line in env_file(root).read_text().splitlines():
        key, _, value = line.partition("=")
        if canonical(key) in ("UPDATE_REPOSITORY", "UPDATE_GITHUB_TOKEN", "STYRIMP_VERSION"):
            values[key] = value.strip("'")
    values = normalized(values)
    return (values.get("UPDATE_REPOSITORY") or "Rismondo-NET/STYRIMP",
            values.get("UPDATE_GITHUB_TOKEN", ""), values["STYRIMP_VERSION"])


def write_token(root, token):
    """Replace the token only. The host administrator alone chooses the repository."""
    path = env_file(root)
    tmp = path.with_suffix(".env.new")
    lines = [line for line in path.read_text().splitlines() if not line.startswith("UPDATE_GITHUB_TOKEN=")]
    lines.append(f"UPDATE_GITHUB_TOKEN='{token}'")
    owner = path.stat()
    tmp.unlink(missing_ok=True)
    try:
        with os.fdopen(os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o600), "w") as stream:
            os.fchown(stream.fileno(), owner.st_uid, owner.st_gid)
            stream.write("\n".join(lines) + "\n")
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(tmp, path)
    finally:
        tmp.unlink(missing_ok=True)
    fsync_dir(root)


def read(path, default=None):
    return json.loads(path.read_bytes()) if path.exists() else default


class Updater:
    def __init__(self, root):
        self.root = root
        self.private = root / ".updater"
        self.exchange = root / "update"
        self.status = self.exchange / "status.json"
        self.record = self.private / "record.json"
        self.package = self.private / "release.tar.gz"
        self.stage = self.private / "staging"
        self.journal = self.private / "journal"
        self.operation = self.private / "operation"
        self.repo, self.token, self.version = settings(root)
        self.data = read(self.record, {})

    def publish(self):
        save(self.record, self.data)
        self.publish_status()

    def publish_status(self, progress=None):
        public = {key: self.data.get(key) for key in
                  ("state", "cause", "lastCheck", "lastResult", "requestId", "step")}
        public.update(installedVersion=self.version, repository=self.repo, connected=True, tokenStored=bool(self.token))
        public["retryAt"] = utc(self.data["retry"]) if self.data.get("retry") else None
        item = self.data.get("offer")
        public["release"] = self.release(item) if item else None
        installed = self.data.get("installedRelease")
        if installed and installed["version"] == self.version and installed["repository"] == self.repo:
            public["installedRelease"] = self.release(installed)
        if self.data.get("state") in ("installing", "recovery"):
            public["fromVersion"] = self.data.get("installed")
        if progress:
            public["progress"] = progress
        save(self.status, public, 0o640, sync_directory=progress is None)

    @staticmethod
    def release(item):
        # Also bound older offers that were limited by character count.
        result = dict(version=item["version"], releaseId=item["releaseId"], **notes(item["notes"]))
        result["notesTruncated"] |= item.get("notesTruncated", False)
        return result

    def reset(self):
        self.data.update(offer=None, lastCheck=None, cause=None, step=None,
                         repository=self.repo, installed=self.version,
                         state="ready")
        self.package.unlink(missing_ok=True)
        self.publish()

    def finish(self, state, cause=None, rolled_back=False):
        request = self.data.pop("pending", None)
        self.data.update(state=state, cause=cause, step=None)
        if request:
            self.data["lastResult"] = dict(id=request["id"], action=request["action"],
                                           version=request.get("version"), state=state,
                                           cause=cause, at=utc(), rolledBack=rolled_back)
        self.publish()

    def install_result(self):
        phase = self.journal.read_text().strip() if self.journal.exists() else ""
        if phase == "complete":
            self.version = settings(self.root)[2]
            item = self.data.get("offer")
            if item and item["version"] == self.version:
                self.data["installedRelease"] = dict(self.release(item), repository=self.data["repository"])
            self.data.update(offer=None, installed=self.version)
            self.finish("complete")
            self.package.unlink(missing_ok=True)
        elif phase == "failed":
            cause = (self.operation / "failure").read_text().strip()
            self.finish("failed", cause, (self.operation / "restored").exists())
        elif phase:
            self.data.update(state="recovery", step=phase, cause="forward" if phase in ("commit", "start", "refresh") else "recovery")
            self.publish()
            raise Failure("recovery")
        else:
            self.finish("failed", "interrupted")
        self.journal.unlink(missing_ok=True)
        fsync_dir(self.private)

    def run_script(self, script, *args, tree=None):
        env = dict(os.environ, STYRIMP_INSTALL_ROOT=str(self.root), STYRIMP_CONSOLE_UPDATE="1")
        if env_file(self.root).stem == "skye":
            # A reboot during refresh can leave the old transaction driver in operation/.
            env.update(SKYE_INSTALL_ROOT=str(self.root), SKYE_CONSOLE_UPDATE="1")
        if tree is not None:
            env["STYRIMP_PREPARED_TREE"] = str(tree)
        env.pop("UPDATE_GITHUB_TOKEN", None)
        # Keep the transaction lock across an unexpected exit of the Python parent.
        result = subprocess.run(["bash", str(script), *args], env=env, stdin=subprocess.DEVNULL,
                                stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, pass_fds=(self.lock_fd,))
        if tree is not None and result.returncode == 42 and not self.journal.exists():
            self.finish("failed", "staff_membership")
            return
        self.install_result()

    def recover(self):
        if self.journal.exists():
            if self.journal.read_text().strip() in ("complete", "failed"):
                self.install_result()
            else:
                self.run_script(self.operation / "update-steps.sh", "resume")
            return True
        if self.data.get("pending") or self.data.get("state") in ("checking", "preparing", "installing"):
            # A crash can land after pending was persisted but before the
            # receipt and unlink. Retire that claim and never execute it later.
            if self.data.get("pending"):
                self.retire(self.data["pending"])
                if self.data["pending"]["action"] == "schedule":
                    self.schedule(self.data["pending"]["enabled"])
                    return True
                if self.data["pending"]["action"] == "source":
                    # The token on disk is either the old or the new one. Report what is there.
                    self.reset()
                    self.finish(self.data["state"], "interrupted")
                    return True
            self.finish("failed", "interrupted")
            return True
        return False

    def retire(self, request):
        receipts = self.private / "receipts"
        receipts.mkdir(mode=0o700, exist_ok=True)
        (receipts / request["id"]).touch()
        fsync_dir(receipts)
        (self.private / "claimed").unlink(missing_ok=True)
        fsync_dir(self.private)

    def discard_partial(self):
        """Remove what a crash left behind: both files can hold a token. The caller holds both locks."""
        env_file(self.root).with_suffix(".env.new").unlink(missing_ok=True)
        for path in (self.exchange / "inbox").glob("[0-9a-f]" * 32 + ".tmp"):
            with contextlib.suppress(OSError):
                path.unlink()

    def connect(self, token):
        """Try a new token first. The working one stays in place until GitHub accepts the new one."""
        previous = self.data["state"]
        offer = None
        try:
            require(previous != "prepared", "changed")
            if token:
                require((self.data.get("retry") or 0) <= time.time(), "limited")
                self.data.update(state="checking", cause=None, retry=None)
                self.publish()
                offer = GitHub(self.repo, token).latest(self.version)
            write_token(self.root, token)
        except Exception as error:
            if isinstance(error, Failure) and error.retry:
                self.data["retry"] = error.retry
            saved = settings(self.root)[1]
            if saved != self.token:
                self.token = saved
                self.reset()
                previous = self.data["state"]
            self.finish(previous, error.cause if isinstance(error, Failure) else "source")
            return
        self.token = token
        self.reset()
        if token:
            self.data.update(offer=offer, lastCheck=utc())
        self.finish("ready" if not token else "available" if offer else "current")

    def schedule(self, enabled):
        # Idempotent on recovery, including a cut between enable and start.
        timer = "styrimp-updater.timer"
        result = subprocess.run(["systemctl", "enable" if enabled else "disable", "--now", timer])
        actual = subprocess.run(["systemctl", "is-enabled", "--quiet", timer]).returncode == 0
        active = subprocess.run(["systemctl", "is-active", "--quiet", timer]).returncode == 0
        save(self.exchange / "checks.json", dict(enabled=actual and active), 0o640)
        cause = None if result.returncode == 0 and actual == active == enabled else "schedule"
        # The schedule has its own receipt. The status of a release and its reason stay as they were.
        request = self.data.pop("pending")
        self.data["lastResult"] = dict(id=request["id"], action="schedule", version=None, state=self.data["state"],
                                       cause=cause, at=utc(), rolledBack=False)
        self.publish()

    def execute(self, request):
        action = request["action"] if request else "check"
        previous = self.data["state"]
        item = self.data.get("offer")
        if request:
            self.data.update(pending=request, requestId=request["id"])
        try:
            if action != "check":
                require(item and newer(item["version"], self.version)
                        and all(request[k] == item[k] for k in ("version", "releaseId")), "changed")
            require((previous == "prepared") == (action in ("install", "cancel")), "changed")
            if action in ("check", "prepare"):
                require((self.data.get("retry") or 0) <= time.time(), "limited")
                self.data["retry"] = None
                github = GitHub(self.repo, self.token)
            if action == "check":
                self.data.update(state="checking", cause=None)
                self.publish()
                item = github.latest(self.version)
                self.data.update(offer=item, lastCheck=utc())
                self.finish("available" if item else "current")
            elif action == "cancel":
                self.package.unlink(missing_ok=True)
                self.finish("available")
            else:
                self.data.update(state="preparing" if action == "prepare" else "installing", cause=None)
                self.publish()
                if action == "prepare":
                    # Only the verified archive size measures the download. Never journal samples.
                    github.progress = lambda done, total: self.publish_status(dict(done=done, total=total))
                    try:
                        github.download(item, self.package)
                    finally:
                        with contextlib.suppress(OSError):
                            self.publish_status()
                require(self.package.is_file() and self.package.stat().st_size == item["size"], "digest")
                with self.package.open("rb") as stream:
                    digest = hashlib.sha256()
                    for block in iter(lambda: stream.read(65536), b""):
                        digest.update(block)
                    require(digest.hexdigest() == item["digest"], "digest")
                if self.stage.exists():
                    shutil.rmtree(self.stage)
                tree = unpack(self.package, self.stage, item["version"])
                if action == "prepare":
                    self.finish("prepared")
                else:
                    self.run_script(self.private / "update.sh", tree=tree)
        except Exception as error:
            if self.journal.exists():
                raise
            if isinstance(error, Failure) and error.retry:
                self.data["retry"] = error.retry
            cause = error.cause if isinstance(error, Failure) else "source"
            if action == "check" and previous != "prepared":
                self.data["offer"] = None
            self.finish("prepared" if previous == "prepared" and cause == "changed" else "failed", cause)
        finally:
            if self.stage.exists() and not self.journal.exists():
                shutil.rmtree(self.stage)

    def run(self, mode, lock_fd):
        self.lock_fd = lock_fd
        if mode == "init":
            if self.data.get("pending") and not self.journal.exists():
                self.recover()
            self.reset()
            return
        if mode == "test":
            require(not self.journal.exists() and not self.data.get("pending"), "recovery")
            require((self.data.get("retry") or 0) <= time.time(), "limited")
            try:
                GitHub(self.repo, self.token).latest(self.version)
            except Failure as error:
                if error.retry:
                    self.data["retry"] = error.retry
                    self.publish()
                raise
            return
        self.discard_partial()
        if self.recover():
            return
        if (self.data.get("installed") != self.version or self.data.get("repository") != self.repo
                or self.data.get("state") == "unconfigured"):
            self.reset()
        # Republish after a crash between private and public writes.
        self.publish()
        if mode == "recover":
            return
        request = claim(self.exchange / "inbox", self.private)
        if request:
            # One durable receipt per request also rejects replays after intervening actions.
            if not (self.private / "receipts" / request["id"]).exists():
                # The token goes to the environment file only, never into a record or status.
                token = request.pop("token", None)
                self.data.update(pending=request, requestId=request["id"])
                save(self.record, self.data)
                self.retire(request)
                if request["action"] == "schedule":
                    self.schedule(request["enabled"])
                elif token is not None:
                    self.connect(token)
                else:
                    self.execute(request)
            else:
                (self.private / "claimed").unlink()
        elif self.data["state"] != "prepared" and (self.data.get("retry") or 0) <= time.time():
            if subprocess.run(["systemctl", "is-enabled", "--quiet", "styrimp-updater.timer"]).returncode == 0:
                self.execute(None)


def main():
    os.umask(0o077)
    root = install_root()
    mode = sys.argv[1] if len(sys.argv) > 1 else "run"
    require(mode in ("init", "test", "recover", "run", "progress"))
    if mode == "progress":
        updater = Updater(root)
        updater.data["step"] = updater.journal.read_text().strip()
        updater.publish()
        return
    if mode == "init":
        # The calling installer already holds the installation lock.
        Updater(root).run(mode, -1)
        return
    with (root / ".updater/lock").open("a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        require(not (root / ".updater/settings-journal").exists(), "recovery")
        require(not (root / ".updater/backup-journal").exists(), "recovery")
        # An update that goes back runs its own restore and has to be able to finish it.
        require((root / ".updater/journal").exists() or not (root / ".updater/restore-journal").exists(), "recovery")
        with (root / "update/queue.lock").open("r") as queue:
            fcntl.flock(queue, fcntl.LOCK_EX)
            Updater(root).run(mode, lock.fileno())


if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        # Never log network exceptions, signed URLs, responses or request bytes.
        if isinstance(error, Failure) and error.cause == "repository":
            sys.exit("GitHub could not find the repository or it is private. Check the name. Private forks need a GitHub read token.")
        sys.exit("STYRIMP update did not finish. Check the update source and recovery instructions in INSTALL.md.")
