#!/usr/bin/env python3
"""Package one platform from Docker and load it without registry access."""
import argparse
import contextlib
import fcntl
import gzip
import hashlib
import io
import json
import os
from pathlib import Path
import re
import secrets
import signal
import stat
import shutil
import subprocess
import sys
import tarfile
import tempfile
import zlib

DEPLOY = Path(__file__).resolve().parent
sys.path.insert(0, str(DEPLOY))
import guest
from updater import INSTALLED, env_file, install_root
from guest import bundle_name as filename

LOCK = json.loads((DEPLOY / "images.lock").read_text())
INVALID = "Invalid image bundle. Download the matching bundle and checksum again."
LIMIT = 2 << 30
DAMAGED = (gzip.BadGzipFile, EOFError, ValueError, TypeError, KeyError, AttributeError, RecursionError, zlib.error, tarfile.TarError)


class Problem(Exception):
    pass


def require(ok, message=INVALID):
    if not ok:
        raise Problem(message)


def docker(*args):
    subprocess.run(["docker", *args], check=True, stdout=subprocess.DEVNULL,
                   stderr=subprocess.DEVNULL)


def platform():
    require(guest.local_engine(), "Use the guest's default local Docker Engine.")
    target = guest.output("docker", "version", "-f", "{{.Server.Os}}/{{.Server.Arch}}")
    require(target in LOCK["platforms"], "Check Docker is running on Linux amd64 or arm64.")
    return target


def check_space():
    root = guest.output("docker", "info", "-f", "{{.DockerRootDir}}")
    driver = guest.output("docker", "info", "-f", "{{json .DriverStatus}}")
    require(driver is not None, "Check the Docker storage driver with docker info.")
    paths = [root]
    if "io.containerd.snapshotter.v1" in driver:
        paths.append(guest.containerd_root())
    for path in paths:
        require(path and Path(path).is_absolute(), "Check Docker and containerd storage paths.")
        require(guest.space(Path(path)) >= guest.IMAGE_MIB, f"Free at least 6 GiB on {path} and retry.")
    require(guest.space(Path("/var/tmp")) >= guest.TEMP_MIB, "Free at least 4 GiB in /var/tmp and retry.")


def digest(stream):
    h = hashlib.sha256()
    for block in iter(lambda: stream.read(1024 * 1024), b""):
        h.update(block)
    return "sha256:" + h.hexdigest()


def read_small(archive, member):
    require(member.isreg() and member.size <= 1 << 20)
    return archive.extractfile(member).read()


def config_id(data, target):
    config = json.loads(data)
    require(config["os"] + "/" + config["architecture"] == target,
            "Wrong image platform. Download the bundle for " + target + ".")
    return digest(io.BytesIO(data))


def saved_images(archive, names, target):
    # Both Docker stores export manifest.json. The config bytes survive a
    # save/load round trip even when Docker reports a manifest or index ID.
    result = {}
    for entry in json.loads(read_small(archive, archive.getmember("manifest.json"))):
        config = archive.getmember(entry["Config"])
        identity = config_id(read_small(archive, config), target)
        for tag in entry["RepoTags"]:
            name = tag.removeprefix("docker.io/library/")
            require(name in names and name not in result, "Check the version tags of the four local images.")
            result[name] = (identity, config, entry["Layers"])
    require(result.keys() == set(names), "Docker did not save all four images. Check the local tags.")
    return result


def add_json(archive, value):
    data = json.dumps(value).encode()
    member = tarfile.TarInfo("manifest.json")
    member.size = len(data)
    archive.addfile(member, io.BytesIO(data))


def create(folder, version, target, names):
    folder.mkdir(parents=True, exist_ok=True)
    path = folder / filename(version, target)
    with tempfile.TemporaryDirectory(dir=folder) as temp:
        raw = Path(temp) / "docker.tar"
        docker("save", "-o", raw, *names)
        with tarfile.open(raw, "r:") as source, tarfile.open(Path(temp) / path.name, "w:gz", compresslevel=3) as bundle:
            images, blobs = {}, {}
            for name, (identity, config, layers) in saved_images(source, names, target).items():
                require(names[name] in (None, identity),
                        "Runtime image differs from images.lock. Run images.py pull first.")
                blobs[identity] = config
                ids = []
                for layer in layers:
                    member = source.getmember(layer)
                    require(member.isreg())
                    key = digest(source.extractfile(member))
                    blobs[key] = member
                    ids.append(key)
                images[name] = dict(id=identity, layers=ids)
            require(sum(m.size for m in blobs.values()) <= LIMIT, "The unpacked images exceed 2 GiB.")
            add_json(bundle, dict(version=version, platform=target, images=images))
            for key, member in blobs.items():
                item = tarfile.TarInfo(key[7:])
                item.size = member.size
                bundle.addfile(item, source.extractfile(member))
        (Path(temp) / path.name).replace(path)
    with path.open("rb") as stream:
        Path(str(path) + ".sha256").write_text(f"{digest(stream)[7:]}  {path.name}\n")
    print(path)


class HashedLayer:
    def __init__(self, stream):
        self.stream = stream
        self.hash = hashlib.sha256()

    def read(self, size):
        block = self.stream.read(size)
        self.hash.update(block)
        return block


class Bounded:
    # Limit tar extension headers as well as payloads on Python 3.9.
    def __init__(self, stream):
        self.stream = stream
        self.remaining = 4 << 20
        self.payload = LIMIT

    def accept(self, size):
        require(0 < size <= self.payload)
        self.payload -= size
        self.remaining += size

    def read(self, size):
        require(0 <= size <= min(self.remaining, 1 << 20))
        data = self.stream.read(size)
        self.remaining -= len(data)
        return data


def prepare(bundle, budget, raw, version, target, names, staged):
    # Construct only Docker's manifest and referenced blobs. Never extract
    # archive paths or pass through an OCI index that could add other tags.
    first = bundle.next()
    require(first and first.name == "manifest.json")
    manifest = json.loads(read_small(bundle, first))
    require(manifest["version"] == version and manifest["platform"] == target,
            "Wrong bundle version or platform. Download the matching release.")
    images = manifest["images"]
    require(images.keys() == names.keys())
    wanted, ids, entries = set(), {}, []
    for name, pin in names.items():
        identity, layers = images[name]["id"], images[name]["layers"]
        require((not pin or identity == pin) and isinstance(layers, list) and 0 < len(layers) <= 128)
        ids[staged[name]] = identity
        wanted.update([identity, *layers])
        entries.append(dict(Config=identity[7:], Layers=[key[7:] for key in layers], RepoTags=[staged[name]]))
    require(all(re.fullmatch("sha256:[0-9a-f]{64}", key) for key in wanted))
    with tarfile.open(raw, "w") as archive:
        add_json(archive, entries)
        while (item := bundle.next()) is not None:
            key = "sha256:" + item.name
            require(key in wanted and item.type == tarfile.REGTYPE and not item.sparse and 0 < item.size <= LIMIT)
            budget.accept(item.size)
            wanted.remove(key)
            clean = tarfile.TarInfo(item.name)
            clean.size = item.size
            if key in ids.values():
                data = read_small(bundle, item)
                require(config_id(data, target) == key)
                archive.addfile(clean, io.BytesIO(data))
            else:
                layer = HashedLayer(bundle.extractfile(item))
                archive.addfile(clean, layer)
                require(layer.hash.hexdigest() == item.name)
        require(not wanted)
    return ids


def installed_tags(names, version):
    # A 0.2.0 console upgrade commits the new release under the old tags.
    # A matching offline restore or retained reinstall must supply those tags.
    path = env_file(install_root())
    if path.is_file():
        lines = path.read_text().splitlines()
        if f"SKYE_VERSION='{version}'" in lines and not any(line.startswith("STYRIMP_VERSION=") for line in lines):
            return {name.replace("styrimp-", "skye-", 1): value for name, value in names.items()}
    return names


def publish(raw, staged, ids, target, trial):
    changed = {}
    try:
        docker("load", "-i", raw)
        raw.unlink()
        docker("save", "-o", raw, *ids)
        with tarfile.open(raw, "r:") as check:
            require({k: v[0] for k, v in saved_images(check, ids, target).items()} == ids,
                    "Docker loaded different images. Check the image store and retry.")
        for name, tag in staged.items():
            dest = name.split(":")[0] + ":update-trial" if trial and name.startswith("styrimp-") else name
            previous = guest.output("docker", "image", "ls", "--no-trunc", "--format", "{{.ID}}", dest)
            require(previous is not None, "Cannot check local tags. Check Docker and retry.")
            docker("image", "tag", tag, dest)
            changed[dest] = previous
            # IDs can be store-specific here. Both tags are on the same daemon.
            refs = guest.output("docker", "image", "inspect", "-f", "{{.Id}}", tag, dest)
            require(refs and len(refs.splitlines()) == 2 and len(set(refs.splitlines())) == 1,
                    "Docker could not confirm the loaded tags. Check the image store and retry.")
    except BaseException:
        for dest, old in changed.items():
            if old:
                cleanup("tag", old, dest)
            else:
                cleanup("rm", dest)
        raise
    finally:
        for tag in ids:
            cleanup("rm", tag)


def cleanup(*args):
    try:
        docker("image", *args)
    except subprocess.CalledProcessError:
        pass  # A failed load may have created only some staging tags.


TEMP_ROOT = Path("/var/tmp")
PREFIX = "styrimp-image-import-"
RUNNING = Path("/run/styrimp-images.lock")


@contextlib.contextmanager
def exclusive():
    # Its own lock: a direct load during a restore holds no installation lock.
    with os.fdopen(os.open(RUNNING, os.O_RDWR | os.O_CREAT | os.O_NOFOLLOW, 0o600), "rb") as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise Problem("Another image bundle is loading. Wait for it to finish and retry.")
        yield


def cleanup_imports():
    with exclusive():
        remove_leftovers()


def remove_leftovers():
    for path in TEMP_ROOT.glob(PREFIX + "*"):
        if not re.fullmatch(PREFIX + r"[a-z0-9_]{8}", path.name):
            continue
        info = path.lstat()
        if info.st_uid == 0 and stat.S_ISDIR(info.st_mode):
            shutil.rmtree(path)
    tags = guest.output("docker", "image", "ls", "--format", "{{.Repository}}:{{.Tag}}")
    require(tags is not None, "Cannot list staging images. Check Docker and retry.")
    for tag in tags.splitlines():
        if re.fullmatch(r"(?:styrimp|skye)-import-[0-9a-f]{24}:[0-3]", tag):
            cleanup("rm", tag)


def load(path, version, target, names, trial):
    require(path.name == filename(version, target), "Use the original bundle filename for this version and platform.")
    checksum = Path(str(path) + ".sha256")
    require(path.is_file(), f"Missing bundle {path}. Copy it here and retry.")
    require(checksum.is_file(), f"Missing checksum {checksum}. Copy it beside the bundle.")
    require(checksum.stat().st_size <= 512 and path.stat().st_size < LIMIT)
    try:
        with exclusive():
            remove_leftovers()
            unpack(path, checksum, version, target, names, trial)
    except OSError as error:
        if isinstance(error, DAMAGED) or error.filename:
            raise
        raise Problem(f"{error.strerror or 'File operation failed'} at {TEMP_ROOT}. Check access and disk space.")


def unpack(path, checksum, version, target, names, trial):
    token = secrets.token_hex(12)
    staged = {name: f"styrimp-import-{token}:{i}" for i, name in enumerate(names)}
    check_space()
    with tempfile.TemporaryDirectory(dir=TEMP_ROOT, prefix=PREFIX) as temp:
        raw = Path(temp) / "docker.tar"
        with tempfile.TemporaryFile(dir=temp) as stream:
            with path.open("rb") as source:
                shutil.copyfileobj(source, stream, 1 << 20)
            stream.seek(0)
            require(checksum.read_text().strip() == f"{digest(stream)[7:]}  {path.name}",
                    "Image checksum mismatch. Download both files again.")
            stream.seek(0)
            with gzip.GzipFile(fileobj=stream) as data:
                budget = Bounded(data)
                with tarfile.open(fileobj=budget, mode="r|") as bundle:
                    ids = prepare(bundle, budget, raw, version, target, names, staged)
        publish(raw, staged if trial else installed_tags(staged, version), ids, target, trial)


def release_images(version, target):
    return {f"styrimp-api:{version}": None, f"styrimp-web:{version}": None, **LOCK["platforms"][target]}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="action", required=True)
    commands.add_parser("pull", help="Fetch locked PostgreSQL and Caddy images on the build machine.")
    save = commands.add_parser("create")
    save.add_argument("--version", required=True)
    save.add_argument("--output", type=Path, required=True)
    restore = commands.add_parser("load")
    restore.add_argument("file", type=Path)
    restore.add_argument("--version", required=True)
    restore.add_argument("--trial", action="store_true", help="Stage application images for the update driver.")
    args = parser.parse_args()
    target = platform()
    if args.action == "pull":
        for tag, pin in LOCK["runtime"].items():
            ref = tag.split(":")[0] + "@" + pin
            docker("pull", "--platform", target, ref)
            docker("image", "tag", ref, tag)
        return
    require(re.fullmatch(INSTALLED, args.version), "Use the version in the release VERSION file.")
    names = release_images(args.version, target)
    if args.action == "create":
        create(args.output, args.version, target, names)
    else:
        load(args.file, args.version, target, names, args.trial)


def terminate(signum, frame):
    raise KeyboardInterrupt


if __name__ == "__main__":
    for number in (signal.SIGTERM, signal.SIGHUP):
        signal.signal(number, terminate)
    try:
        main()
    except KeyboardInterrupt:
        sys.exit("Image operation interrupted. Retry when ready.")
    except Problem as error:
        sys.exit(str(error))
    except subprocess.CalledProcessError as error:
        sys.exit(f"Docker {error.cmd[1]} failed. Check local images, disk space and Docker, then retry.")
    except DAMAGED:
        sys.exit(INVALID)
    except OSError as error:
        sys.exit(f"{error.strerror or 'File operation failed'} at {error.filename or TEMP_ROOT}. Check access and disk space.")
