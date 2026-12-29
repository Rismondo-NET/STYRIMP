#!/usr/bin/env python3
"""Collect corresponding sources for the tested Linux amd64 image archive.

Use the archive created by deploy/images.py, or a Docker-format save of
the four config IDs (podman save --multi-image-archive -o images.tar ...).
Run inventory IMAGES CACHE, fetch CACHE, bundle CACHE TAR, verify TAR IMAGES.
"""
import argparse
import base64
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
import gzip
import hashlib
import io
import json
import posixpath
import stat
from pathlib import Path
import re
import sys
import tarfile
import tempfile
import threading
import time
import urllib.request
from urllib.parse import quote, urlsplit
import zipfile

ROOT = Path(__file__).resolve().parents[1]
LIMIT = 6_000_000_000
LOCK = threading.Lock()


def require(ok, message):
    if not ok:
        raise ValueError(message)


def safe(name):
    require(name and not re.search(r"[\\\x00-\x1f]", name) and not name.startswith("/")
            and ".." not in name.split("/"), f"Unsafe archive path {name!r}")
    return name


def component(name):
    require(re.fullmatch(r"[a-zA-Z0-9][a-zA-Z0-9._+~:-]*", name), "Invalid package name or version")
    return name


def digest(path, algorithm="sha256"):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, algorithm).hexdigest()


class Cache:
    def __init__(self, path):
        self.path = path
        path.mkdir(parents=True, exist_ok=True)
        self.used = sum(p.stat().st_size for p in path.rglob("*") if p.is_file())

    def get(self, url, checksum=None, algorithm="sha256"):
        key = hashlib.sha256(url.encode()).hexdigest()
        path = self.path / key
        if not path.exists():
            for attempt in range(3):
                try:
                    self.download(url, path)
                    break
                except OSError:
                    if attempt == 2:
                        raise
                    time.sleep(2 ** attempt)
        if checksum:
            require(digest(path, algorithm) == checksum, f"Checksum mismatch for {url}")
        return path

    def download(self, url, path):
        request = urllib.request.Request(url, headers={"User-Agent": "source-archive"})
        with urllib.request.urlopen(request, timeout=60) as response, tempfile.NamedTemporaryFile(
                dir=self.path, delete=False) as out:
            temp = Path(out.name)
            try:
                while data := response.read(1 << 20):
                    with LOCK:
                        require(self.used + len(data) <= LIMIT, "Source cache would exceed 6 GB")
                        self.used += len(data)
                    out.write(data)
                require(out.tell() and int(response.headers.get("Content-Length", out.tell())) == out.tell(),
                        f"Incomplete download from {url}")
                out.flush()
                temp.replace(path)
            finally:
                temp.unlink(missing_ok=True)


def debian(cache, kind, name, version):
    filename = f"{name}_{version.split(':')[-1]}.dsc"
    if kind == "debian":
        url = f"https://snapshot.debian.org/mr/package/{name}/{quote(version)}/srcfiles?fileinfo=1"
        info = json.loads(cache.get(url).read_bytes())["fileinfo"]
        hashes = {entry["name"]: key for key, entries in info.items() for entry in entries}
        def get(file):
            key = hashes[file]
            require(re.fullmatch("[0-9a-f]{40}", key), "Invalid snapshot hash")
            return cache.get("https://snapshot.debian.org/file/" + key, key, "sha1")
    else:
        prefix = (f"https://launchpad.net/ubuntu/+archive/primary/+sourcefiles/{name}/{quote(version)}/"
                  if kind == "ubuntu" else f"https://apt.postgresql.org/pub/repos/apt/pool/main/p/{name}/")
        def get(file):
            return cache.get(prefix + file)
    dsc = get(filename)
    rows = dsc_files(dsc.read_text(), name, version)
    files = {filename: dsc}
    for checksum, size, file in rows:
        path = get(component(file))
        require(path.stat().st_size == int(size) and digest(path) == checksum, f"Checksum mismatch for {file}")
        files[file] = path
        if rust(name) and ".debian.tar." in file:
            files.update(texts(path))
    return files


def rust(name):
    # Statically linked libraries have no notice in the image. Their texts come from the source package.
    return name.startswith("rust-") or name == "rustc"


def dsc_files(text, name, version):
    require(f"\nSource: {name}\n" in "\n" + text and f"\nVersion: {version}\n" in text, "Wrong .dsc source or version")
    rows = re.findall(r"^ ([0-9a-f]{64}) +(\d+) +(\S+)$", text.split("Checksums-Sha256:\n")[1], re.M)
    require(rows, "Missing .dsc checksums")
    return rows


def go_zip(cache, name, version, checksum):
    escaped = re.sub("[A-Z]", lambda m: "!" + m[0].lower(), name + "/@v/" + version)
    path = cache.get("https://proxy.golang.org/" + safe(escaped) + ".zip")
    return {"module.zip": path, **go_texts(path, name, version, checksum)}


def go_texts(path, name, version, checksum):
    h = hashlib.sha256()
    files = {}
    with zipfile.ZipFile(path) as archive:
        prefix = name + "@" + version + "/"
        for file in sorted(archive.namelist()):
            require(safe(file).startswith(prefix), "Unexpected Go module path")
            require(not stat.S_ISLNK(archive.getinfo(file).external_attr >> 16), "Unexpected Go module link")
            with archive.open(file) as stream:
                value = hashlib.file_digest(stream, "sha256").hexdigest()
            h.update(f"{value}  {file}\n".encode())
            if NOTICE.fullmatch(Path(file).name) and archive.getinfo(file).file_size:
                files["texts/" + file[len(prefix):]] = archive.read(file)
    require("h1:" + base64.b64encode(h.digest()).decode() == checksum, f"Go checksum mismatch for {name}")
    return files


NOTICE = re.compile(r"(licen[cs]es?|copying|copyright|notices?|third-?party-?notices?)([._-].*)?", re.I)


def layer(files, raw):
    changes = {}
    with tarfile.open(fileobj=io.BytesIO(raw), mode="r:") as archive:
        for member in archive:
            name = member.name.removeprefix("./")
            # Nothing is written to disk, and systemd unit names contain backslashes.
            safe(name.replace("\\", ""))
            path = Path(name)
            if path.name.startswith(".wh."):
                target = str(path.parent / path.name[4:])
                if path.name == ".wh..wh..opq":
                    target = str(path.parent)
                for old in list(files):
                    if old == target or old.startswith(target + "/"):
                        del files[old]
            elif member.issym() or member.islnk():
                changes[name] = str((path.parent if member.issym() else Path()) / member.linkname)
            elif member.isfile() and (path.name in ("package.json", "Platform.API.deps.json",
                    "third-party-licenses.txt", "caddy", "gosu") or NOTICE.fullmatch(path.name)
                    or name.startswith(("usr/share/common-licenses/", "var/lib/dpkg/status"))
                    or name.endswith("lib/apk/db/installed")):
                changes[name] = archive.extractfile(member).read()
    files.update(changes)


def resolve(files, name):
    # Resolve links only in the in-memory image, including shared doc folders.
    for _ in range(20):
        if isinstance(files.get(name), bytes):
            return files[name]
        for parent in (Path(name), *Path(name).parents):
            target = files.get(str(parent))
            if isinstance(target, str):
                name = posixpath.normpath("/" + target + "/" + str(Path(name).relative_to(parent))).lstrip("/")
                break
        else:
            break
    raise ValueError(f"Missing license text or file in image: {name}")


def packages(image, files, env, notices):
    def notice(path):
        dest = "notices/" + image + "/" + safe(path)
        notices[dest] = resolve(files, path)
        return dest

    for path in sorted(files):
        if path.startswith("usr/share/common-licenses/") or path in (
                "app/LICENSE", "app/LICENSE.txt", "app/THIRD-PARTY-NOTICES.md", "usr/share/dotnet/ThirdPartyNotices.txt"):
            notice(path)
    if image == "caddy":
        db = next(files[p] for p in files if p.endswith("lib/apk/db/installed"))
        for block in db.decode().strip().split("\n\n"):
            d = dict(line.split(":", 1) for line in block.splitlines() if re.match("[PVLoc]:", line))
            yield dict(type="alpine", name=d["P"], version=d["V"], license=d["L"],
                       source=["alpine", d["o"], d["V"], d["c"]])
    else:
        for block in files["var/lib/dpkg/status"].decode().strip().split("\n\n"):
            d = dict(re.findall(r"^([\w-]+): (.*)$", re.sub(r"\n[ \t]+", " ", block), re.M))
            state = d.get("Status", "").split()
            if state[1:] in (["ok", "not-installed"], ["ok", "config-files"]):
                continue
            name, version = d["Package"], d.get("Version")
            require(state[1:] == ["ok", "installed"] and version, f"Package {name} is not completely installed")
            src, _, v = d.get("Source", name).partition(" (")
            kind = "ubuntu" if image == "api" else "pgdg" if "pgdg" in version else "debian"
            text = notice("usr/share/doc/" + component(name) + "/copyright")
            terms = sorted(set(re.findall(r"^License:[ \t]*(.+)$", notices[text].decode(errors="replace"), re.M)))
            row = dict(type=kind, name=name, version=version, license=terms or "see copyright",
                       notice=text, source=[kind, src, v.rstrip(")") or version])
            for field in ("Built-Using", "Static-Built-Using"):
                if field in d:
                    row[field] = []
                    for item in d[field].split(","):
                        match = re.fullmatch(r"([\w+.-]+) \(= ([^ )]+)\)", item.strip())
                        require(match, f"Unknown {field} entry for {name}")
                        require(rust(match[1]), f"License texts of {match[1]} in {name} need review")
                        row[field].append(["ubuntu" if kind == "ubuntu" else "debian", *match.groups()])
            yield row

    if image in ("postgres", "caddy"):
        binary = files["usr/bin/caddy" if image == "caddy" else "usr/local/bin/gosu"]
        start = binary.index(b"\xff Go buildinf:")
        require(binary[start + 15] & 2, "Unsupported Go build information")
        offset = start + 32
        for index in range(2):
            size = shift = 0
            while True:
                byte = binary[offset]
                offset += 1
                size |= (byte & 127) << shift
                if byte < 128:
                    break
                shift += 7
            data = binary[offset:offset + size]
            offset += size
            if index == 0:
                go = data.decode()
                yield dict(type="runtime", name="Go", version=go, license="BSD-3-Clause", source=["github", "go", go])
        info = data[16:-16].decode()
        revision = re.search(r"build\tvcs.revision=(\S+)", info)[1]
        name = "caddy" if image == "caddy" else "gosu"
        yield dict(type="binary", name=name, version=revision, license="Apache-2.0",
                   source=["github", name, revision])
        for line in info.splitlines():
            require(not line.startswith("=>"), "Go replacement needs review")
            if line.startswith("dep\t"):
                _, module, version, checksum = line.split("\t")
                yield dict(type="go", name=module, version=version, license="see module text",
                           source=["go", module, version, checksum])
        return

    index = notice("app/" + ("public/" if image == "web" else "") + "third-party-licenses.txt")
    terms = dict(re.findall(r"^(.+?) \| (.+?) \| [\d, ]+$", notices[index].decode(), re.M))
    if image == "api":
        yield dict(type="runtime", name=".NET", version=env["DOTNET_VERSION"], license="MIT",
                   notice=notice("usr/share/dotnet/LICENSE.txt"))
        for key, lib in json.loads(files["app/Platform.API.deps.json"])["libraries"].items():
            if lib["type"] != "package":
                continue
            name, version = key.split("/")
            row = dict(type="nuget", name=name, version=version, license=terms[name], notice=index)
            if name.startswith("Hangfire"):
                project = "Hangfire.PostgreSql" if name == "Hangfire.PostgreSql" else "Hangfire"
                row["source"] = ["github", project, version]
            yield row
    else:
        node = ["github", "node", env["NODE_VERSION"]]
        yield dict(type="runtime", name="Node.js", version=node[2], license="MIT",
                   notice=notice("usr/local/LICENSE"), source=node)
        for path in sorted(files):
            if not path.endswith("/package.json") or not isinstance(files[path], bytes):
                continue
            pkg = json.loads(files[path])
            if not pkg.get("name") or not (pkg.get("version") or pkg.get("license")):
                continue
            folder = path.rsplit("/", 1)[0]
            text = next((notice(p) for p in sorted(files) if p.rpartition("/")[0] == folder
                         and NOTICE.fullmatch(Path(p).name)), None)
            if not text:
                if folder.startswith("app/"):
                    key = folder.split("/compiled/")[-1] + " (in next)" if "/compiled/" in folder else pkg["name"]
                    require(key in terms, f"Missing license text for {key}")
                    text = index
                else:
                    text = "licenses/" + component(pkg["license"]) + ".txt"
            yield dict(type="npm", path=folder, author=pkg.get("author"), name=pkg["name"], version=pkg.get("version", "bundled"),
                       license=pkg.get("license") or "see text", notice=text)


@contextmanager
def image_tar(path):
    with path.open("rb") as stream:
        compressed = stream.read(2) == b"\x1f\x8b"
    if not compressed:
        with tarfile.open(path, "r:") as archive:
            yield archive
        return
    with tempfile.TemporaryFile(dir=path.parent) as temp, gzip.open(path) as stream:
        while block := stream.read(1 << 20):
            require(temp.tell() + len(block) <= (2 << 30) + (1 << 20), "Image archive too large")
            temp.write(block)
        temp.seek(0)
        with tarfile.open(fileobj=temp, mode="r:") as archive:
            yield archive


def inventory(path):
    images, notices = {}, {}
    with image_tar(path) as archive:
        def read(name):
            member = archive.getmember(safe(name))
            require(member.isfile(), "Unexpected image archive link")
            return archive.extractfile(member).read()

        manifest = json.loads(read("manifest.json"))
        if isinstance(manifest, list):
            entries = [(None, e["Config"], e["Layers"]) for e in manifest]
        else:
            require(manifest["platform"] == "linux/amd64", "Expected Linux amd64 images")
            entries = [(tag.split(":")[0].removeprefix("styrimp-"), e["id"][7:], [k[7:] for k in e["layers"]])
                       for tag, e in manifest["images"].items()]
        for expected, config_path, layers in entries:
            data = read(config_path)
            identity = hashlib.sha256(data).hexdigest()
            require(Path(config_path).stem == identity, "Image digest differs")
            identity = "sha256:" + identity
            config = json.loads(data)
            require(config["os"] == "linux" and config["architecture"] == "amd64", "Expected Linux amd64 images")
            env = dict(s.split("=", 1) for s in config["config"]["Env"])
            if "postgres@" + identity in PINS:
                name = "postgres"
            elif "caddy-docker@" + identity in PINS:
                name = "caddy"
            elif "DOTNET_VERSION" in env:
                name = "api"
            elif "NODE_VERSION" in env:
                name = "web"
            else:
                raise ValueError(f"Unknown image digest {identity}. Check the recipe pins.")
            require(expected is None or expected == name, f"Image digest differs for {expected}")
            require(name not in images, f"Duplicate image for {name}")
            files = {}
            for key, diff in zip(layers, config["rootfs"]["diff_ids"], strict=True):
                raw = read(key)
                if not isinstance(manifest, list):
                    require(key == hashlib.sha256(raw).hexdigest(), "Layer checksum mismatch")
                if raw.startswith(b"\x1f\x8b"):
                    raw = gzip.decompress(raw)
                require(diff == "sha256:" + hashlib.sha256(raw).hexdigest(), "Layer differs from image config")
                layer(files, raw)
            rows = list(packages(name, files, env, notices))
            require(any(r["type"] in ("debian", "ubuntu", "alpine") for r in rows), "Missing OS packages")
            for row in rows:
                if "notice" not in row:
                    row["notice"] = folder(row["source"]) + "/texts/"
                    if row["type"] == "alpine" and row["source"][1] in ALPINE_TERMS:
                        row["notice"] = ["licenses/" + term + ".txt" for term in ALPINE_TERMS[row["source"][1]]]
            images[name] = dict(digest=identity, packages=rows)
        require(set(images) == {"api", "web", "postgres", "caddy"}, "Expected four images")
    return images, notices


def texts(path):
    result = {}
    with tarfile.open(path, "r|*") as archive:
        for member in archive:
            safe(member.name)
            if member.isfile() and NOTICE.fullmatch(Path(member.name).name) and member.size:
                result["texts/" + safe(member.name)] = archive.extractfile(member).read()
    return result


UPSTREAM = {"salsa.debian.org", "gitlab.alpinelinux.org", "github.com", "busybox.net", "curl.se",
            "kernel.org", "ftp.gnu.org", "releases.pagure.org", "musl.libc.org", "dev.gentoo.org", "zlib.net"}


def alpine(cache, name, version, commit):
    require(re.fullmatch("[0-9a-f]{40}", commit), "Invalid aports commit")
    tar = cache.get(f"https://codeload.github.com/alpinelinux/aports/tar.gz/{commit}")
    prefix = f"aports-{commit}/main/{name}/"
    files, aliases = {}, {}
    with tarfile.open(tar, "r|*") as archive:
        require(archive.pax_headers.get("comment") == commit, "Wrong aports archive revision")
        for member in archive:
            if member.name.startswith(prefix) and not member.isdir():
                if member.issym():
                    aliases[safe(member.name[len(prefix):])] = safe(member.linkname)
                    continue
                require(member.isfile(), "Unexpected link in Alpine recipe")
                files[safe(member.name[len(prefix):])] = archive.extractfile(member).read()
            elif files:
                break
    for alias, target in aliases.items():
        files[alias] = files[target]
    recipe = files["APKBUILD"].decode()
    values = dict(re.findall(r'^([\w]+)="([^"]*)"', recipe, re.M))
    values.update(re.findall(r"^(\w+)=([\w.-]+)$", recipe, re.M))
    require(values["pkgname"] == name and values["pkgver"] + "-r" + values["pkgrel"] == version,
            "Wrong Alpine source version")
    if name == "alpine-keys" and 'source="$source ${_i#*:}"' in recipe:
        values["source"] = " ".join(item.split(":", 1)[1] for item in values["_arch_keys"].split())
    assignments = re.findall(r"^\s*source\+?=", recipe, re.M)
    require(not assignments or (len(assignments) == 1 and "source" in values), "Unresolved Alpine source")
    sums = {file: sha for sha, file in re.findall(r"^([a-f0-9]{128}) +(.+)$", values.get("sha512sums", ""), re.M)}
    source = re.sub(r"\$(\w+)", lambda m: values[m[1]], values.get("source", ""))
    require(not re.search(r"[$`]", source), "Unresolved Alpine variable")
    for item in source.split():
        alias, _, url = item.rpartition("::")
        if url.startswith("https://"):
            require(urlsplit(url).netloc in UPSTREAM, "Alpine source host needs review")
            file = component(alias or url.rsplit("/", 1)[1])
            sha = sums.pop(file)
            try:
                path = cache.get(url, sha, "sha512")
            except (OSError, ValueError):
                path = cache.get("https://distfiles.alpinelinux.org/distfiles/v3.24/" + file, sha, "sha512")
            files[file] = path
            if ".tar." in file:
                files.update(texts(path))
        else:
            require(item in files, f"Missing Alpine file {item}")
    for file, sha in sums.items():
        require(hashlib.sha512(files[file]).hexdigest() == sha, f"Checksum mismatch for {file}")
    return files


ALPINE_TERMS = {"alpine-base": ["MIT"], "alpine-keys": ["MIT"], "alpine-baselayout": ["GPL-2.0-only"],
                "ca-certificates": ["MIT", "MPL-2.0"]}
PINS = json.loads((ROOT / "tools/image-sources.lock").read_text())
STANDARD = ["github", "license-list-data", "v3.26.0"]


def pinned(name, version):
    require(name + "@" + version in PINS, f"Pin sources for {name} {version} in tools/image-sources.lock")
    return PINS[name + "@" + version]


def source_files(cache, source):
    kind, name, version, *extra = source
    component(version)
    if kind == "go":
        return go_zip(cache, name, version, *extra)
    component(name)
    if kind == "alpine":
        return alpine(cache, name, version, *extra)
    if kind in ("debian", "ubuntu", "pgdg"):
        return debian(cache, kind, name, version)
    require(kind == "github", "Unknown source type")
    pin = pinned(name, version)
    url = f"https://codeload.github.com/{pin['repository']}/tar.gz/{pin['revision']}"
    path = cache.get(url, pin["sha256"])
    if name == "license-list-data":
        with tarfile.open(path) as archive:
            files = {}
            for term in ("ISC", "Apache-2.0", "CC-BY-3.0", "CC0-1.0", "MIT", "GPL-2.0-only", "MPL-2.0"):
                member = archive.getmember("license-list-data-3.26.0/text/" + term + ".txt")
                require(member.isfile(), "Invalid standard license file")
                files[term + ".txt"] = archive.extractfile(member).read()
            return files
    return {name + "-" + pin["revision"] + ".tar.gz": path, **texts(path)}


def required(images):
    yield STANDARD
    for image, record in images.items():
        if image in ("postgres", "caddy"):
            yield ["github", "postgres" if image == "postgres" else "caddy-docker", record["digest"]]
        for row in record["packages"]:
            if "source" in row:
                yield row["source"]
            for field in ("Built-Using", "Static-Built-Using"):
                yield from row.get(field, [])


def folder(source):
    if list(source) == STANDARD:
        return "licenses"
    return safe("sources/" + "/".join(source[:3]))


def encoded(data):
    return (json.dumps(data, sort_keys=True, indent=2) + "\n").encode()


def store(cache, files):
    result = {}
    for name, value in files.items():
        if isinstance(value, bytes):
            key = hashlib.sha256(value).hexdigest()
            path = cache.path / key
            if not path.exists():
                with LOCK:
                    require(cache.used + len(value) <= LIMIT, "Source cache would exceed 6 GB")
                    cache.used += len(value)
                    path.write_bytes(value)
        else:
            path = value
        result[safe(name)] = [path.name, digest(path)]
    return result


def collect(cache, path):
    images, notices = inventory(path)
    (cache.path / "inventory.json").write_bytes(encoded(images))
    (cache.path / "notices.json").write_bytes(encoded(store(cache, notices)))
    for image, item in images.items():
        print(image, item["digest"], len(item["packages"]), "packages")


def fetch(cache):
    images = json.loads((cache.path / "inventory.json").read_bytes())
    sources = {}
    failed = []

    def download(source):
        prefix = folder(source)
        try:
            files = source_files(cache, source)
            sources[prefix] = store(cache, {prefix + "/" + key: val for key, val in files.items()})
        except Exception as error:
            failed.append(f"{prefix}: {error}")

    with ThreadPoolExecutor(6) as pool:
        list(pool.map(download, sorted(set(map(tuple, required(images))))))
    print(f"{len(sources)} sources found, {len(failed)} missing")
    (cache.path / "sources.json").write_bytes(encoded(sources))
    require(not failed, "\n".join(sorted(failed)))


def check(images, sources, hashes, archive=None):
    for source in sorted(set(map(tuple, required(images)))):
        prefix = folder(source)
        entries = sources.get(prefix)
        require(entries, f"Missing source {prefix}")
        for name, checksum in entries.items():
            require(name.startswith(prefix + "/") and hashes.get(name) == checksum,
                    f"Missing file or checksum mismatch for {name}")
        if prefix == "licenses":
            continue
        kind, name = source[:2]
        suffix = {"github": ".tar.gz", "go": "/module.zip", "alpine": "/APKBUILD"}.get(kind, ".dsc")
        require(any(p.endswith(suffix) for p in entries), f"Missing source {prefix}")
        if kind in ("debian", "ubuntu") and rust(name):
            require(any(p.endswith("/copyright") for p in entries), f"Missing license text for {name}")
        if kind == "github":
            pin = pinned(name, source[2])
            require(entries.get(prefix + "/" + name + "-" + pin["revision"] + suffix) == pin["sha256"],
                    f"Wrong source archive for {name}")
        if kind in ("go", "github", "alpine") and not (kind == "alpine" and name in ALPINE_TERMS):
            require(any("/texts/" in p and NOTICE.fullmatch(Path(p).name) for p in entries),
                    f"Missing license text for {prefix}")
        if archive is not None:
            verify_source(archive, source, entries)
    for image in images.values():
        for row in image["packages"]:
            paths = row["notice"] if isinstance(row["notice"], list) else [row["notice"]]
            for path in paths:
                present = any(p.startswith(path) for p in hashes) if path.endswith("/") else path in hashes
                require(present, "Missing license text for " + row["name"])


def verify_source(archive, source, entries):
    kind, name, version, *extra = source
    root = folder(source) + "/"
    if kind == "go":
        stream = archive.extractfile(root + "module.zip")
        for file, value in go_texts(stream, name, version, *extra).items():
            require(entries.get(root + file) == hashlib.sha256(value).hexdigest(), f"Missing license text for {name}")
    elif kind in ("debian", "ubuntu", "pgdg"):
        dsc = archive.extractfile(root + name + "_" + version.split(":")[-1] + ".dsc").read().decode()
        for checksum, size, file in dsc_files(dsc, name, version):
            require(entries.get(root + component(file)) == checksum, f"Missing source or wrong checksum for {file}")
    elif kind == "alpine":
        recipe = archive.extractfile(root + "APKBUILD").read().decode()
        for sha, file in re.findall(r"^([a-f0-9]{128}) +(.+)$", recipe, re.M):
            require(root + safe(file) in entries, f"Missing Alpine source {file}")
            stream = archive.extractfile(root + file)
            require(hashlib.file_digest(stream, "sha512").hexdigest() == sha, f"Checksum mismatch for {file}")


def recipes():
    return {"recipes/" + file: (ROOT / file).read_bytes() for file in (
        "deploy/api.Dockerfile", "deploy/web.Dockerfile", "deploy/images.lock", "tools/image-sources.lock")}


def sums(hashes):
    return "".join(f"{hashes[p]}  {p}\n" for p in sorted(hashes)).encode()


def bundle(cache, target):
    images = json.loads((cache.path / "inventory.json").read_bytes())
    sources = json.loads((cache.path / "sources.json").read_bytes())
    index = {k: {p: v[1] for p, v in group.items()} for k, group in sources.items()}
    files = {"inventory.json": encoded(images), "sources.json": encoded(index), **recipes()}
    hashes = {}
    for group in [json.loads((cache.path / "notices.json").read_bytes()), *sources.values()]:
        for name, (key, checksum) in group.items():
            path = cache.path / component(key)
            require(path.is_file() and digest(path) == checksum, f"Missing file or checksum mismatch for {name}")
            files[safe(name)] = path
            hashes[name] = checksum
    check(images, index, hashes)
    hashes.update({n: hashlib.sha256(v).hexdigest() for n, v in files.items() if isinstance(v, bytes)})
    files["SHA256SUMS"] = sums(hashes)
    with tarfile.open(target, "w") as archive:
        for name, value in sorted(files.items()):
            member = tarfile.TarInfo(name)
            with (io.BytesIO(value) if isinstance(value, bytes) else value.open("rb")) as stream:
                member.size = stream.seek(0, 2)
                stream.seek(0)
                archive.addfile(member, stream)
    size = target.stat().st_size
    print(target.name, size, "bytes,", (2 << 30) - size, "below the release asset limit")
    require(size < 2 << 30, "Source bundle exceeds the release asset limit")
    Path(str(target) + ".sha256").write_text(f"{digest(target)}  {target.name}\n")


def verify(target, path):
    images, notices = inventory(path)
    hashes, metadata = {}, {}
    with tarfile.open(target, "r:") as archive:
        for member in archive:
            name = safe(member.name)
            require(member.isfile() and member.size and name not in hashes, f"Invalid archive entry {name}")
            stream = archive.extractfile(member)
            if name in ("SHA256SUMS", "inventory.json", "sources.json"):
                require(member.size < 16 << 20, "Oversize bundle metadata")
                metadata[name] = stream.read()
                stream.seek(0)
            hashes[name] = hashlib.file_digest(stream, "sha256").hexdigest()
    require(metadata.get("inventory.json") == encoded(images), "Image digest or package inventory differs")
    hashes.pop("SHA256SUMS", None)
    require(metadata.get("SHA256SUMS") == sums(hashes), "Bundle checksum mismatch")
    for name, value in {**notices, **recipes()}.items():
        require(hashes.get(name) == hashlib.sha256(value).hexdigest(), f"Missing or changed license text or recipe {name}")
    with tarfile.open(target, "r:") as archive:
        check(images, json.loads(metadata["sources.json"]), hashes, archive)
    print(f"Verified {len(images)} images and {len(hashes)} files")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    steps = parser.add_subparsers(dest="step", required=True)
    for step, args in (("inventory", ["images", "cache"]), ("fetch", ["cache"]),
                       ("bundle", ["cache", "archive"]), ("verify", ["archive", "images"])):
        command = steps.add_parser(step)
        for arg in args:
            command.add_argument(arg, type=Path)
    args = parser.parse_args()
    if args.step == "inventory":
        collect(Cache(args.cache), args.images)
    elif args.step == "fetch":
        fetch(Cache(args.cache))
    elif args.step == "bundle":
        bundle(Cache(args.cache), args.archive)
    else:
        verify(args.archive, args.images)


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, KeyError, TypeError, IndexError, tarfile.TarError, zipfile.BadZipFile, EOFError) as error:
        sys.exit(f"Image sources: {error}")
