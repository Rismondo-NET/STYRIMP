#!/usr/bin/python3
"""Root side of the console certificate exchange. Only fixed paths reach Caddy."""
import base64
import fcntl
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import socket
import ssl
import stat
import subprocess
import sys
import tempfile
import time
import uuid

sys.path.insert(0, str(Path(__file__).resolve().parent))
from updater import canonical, env_file, install_root, normalized

API_UID = 1654
LIMIT = 2 << 20
DIRECTIVES = {"internal": "internal", "legacy": "/certs/tls.crt /certs/tls.key",
              "a": "/certs/a.crt /certs/a.key", "b": "/certs/b.crt /certs/b.key"}
CERT = re.compile(rb"-----BEGIN CERTIFICATE-----\n([a-zA-Z0-9+/=\n]+)-----END CERTIFICATE-----\n")
KEY = re.compile(rb"-----BEGIN PRIVATE KEY-----\n([a-zA-Z0-9+/=\n]+)-----END PRIVATE KEY-----\n")  # gitleaks:allow (pattern, not a key)


def require(ok):
    if not ok:
        raise ValueError("Invalid certificate request")


def sync(path):
    fd = os.open(path, os.O_DIRECTORY)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


def replace(path, data, mode=0o600):
    tmp = path.with_name(path.name + ".new")
    tmp.unlink(missing_ok=True)
    with tmp.open("xb") as stream:
        os.fchmod(stream.fileno(), mode)
        stream.write(data)
        stream.flush()
        os.fsync(stream.fileno())
    os.replace(tmp, path)
    sync(path.parent)


def save(path, data, mode=0o600):
    replace(path, json.dumps(data).encode(), mode)


def unique(pairs):
    require(len(pairs) == len(dict(pairs)))
    return dict(pairs)


def parse(data):
    item = json.loads(data.decode("utf-8"), object_pairs_hook=unique)
    require(isinstance(item, dict) and all(type(v) is str for v in item.values()))
    common = {"requestId", "deploymentId", "expectedFingerprint"}
    require(common <= item.keys())
    for name in ("requestId", "deploymentId"):
        require(str(uuid.UUID(item[name])) == item[name])
    require(re.fullmatch("[0-9a-f]{64}", item["expectedFingerprint"]))
    if item.keys() == common | {"mode"}:
        require(item["mode"] == "internal")
        item.update(chain="", key="", fingerprint="")
    else:
        require(item.keys() == common | {"fingerprint", "chain", "key"} and item["chain"] and item["key"])
        require(re.fullmatch("[0-9a-f]{64}", item["fingerprint"]))
    return item


def discard(path):
    # Only called after moving the untrusted entry into a root-only directory.
    if stat.S_ISDIR(path.lstat().st_mode):
        shutil.rmtree(path)
    else:
        path.unlink()
    sync(path.parent)


def claim(inbox, private, uid=API_UID, *, name="certificate", limit=LIMIT, parser=parse, retain=False):
    path = private / (name + "-claim")
    fd = os.open(inbox, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
    try:
        info = os.fstat(fd)
        # The inbox inherits setgid from the exchange folder.
        require(info.st_uid == uid and info.st_mode & 0o777 == 0o700)
        # Publication and cleanup both hold the maintenance lock. A partial
        # write can only belong to an interrupted publisher.
        partial = private / (name + "-partial")
        if os.path.lexists(partial):
            discard(partial)
        try:
            os.rename(name + ".tmp", partial, src_dir_fd=fd)
            discard(partial)
        except FileNotFoundError:
            pass
        if not os.path.lexists(path):
            try:
                os.rename(name + ".json", path, src_dir_fd=fd)
            except FileNotFoundError:
                return None
        os.fsync(fd)
        sync(private)
    finally:
        os.close(fd)
    valid = False
    try:
        require(stat.S_ISREG(path.lstat().st_mode))
        with os.fdopen(os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK), "rb") as stream:
            info = os.fstat(stream.fileno())
            require(stat.S_ISREG(info.st_mode) and info.st_nlink == 1 and info.st_uid == uid
                    and stat.S_IMODE(info.st_mode) == 0o600 and 0 < info.st_size <= limit)
            data = stream.read(limit + 1)
            require(len(data) == info.st_size)
            item = parser(data)
            valid = True
            return item
    finally:
        # Validate and install the single in-memory snapshot, never re-open
        # an inode for which a container could still hold a writable fd.
        if not (retain and valid):
            discard(path)


def openssl(*args, data=b""):
    return subprocess.run(["openssl", *args], input=data, capture_output=True,
                          timeout=5, check=True).stdout


def fingerprint(chain):
    return hashlib.sha256(openssl("x509", "-outform", "DER", data=chain)).hexdigest()


def check_self_signature(leaf, public, folder):
    # verify -check_ss_sig requires keyCertSign, which a self-signed
    # server leaf with only digitalSignature deliberately lacks. Ask OpenSSL
    # to verify its signature directly over the encoded TBSCertificate.
    der = openssl("x509", "-outform", "DER", data=leaf)
    fields = re.findall(rb"^ *(\d+):d=1 +hl=(\d+) l= *(\d+) ", openssl("asn1parse", data=leaf), re.M)
    require(len(fields) == 3)
    start, header, length = map(int, fields[0])
    offset, size, count = map(int, fields[2])
    require(offset + size + count == len(der) and der[offset] == 3 and der[offset + size] == 0)
    alg = re.findall(rb"^ +Signature Algorithm: (\S+)$", openssl("x509", "-text", "-noout", data=leaf), re.M)
    require(len(alg) == 2 and alg[0] == alg[1])
    match = re.fullmatch(rb"(?:ecdsa-with-SHA|sha)(256|384|512)(?:WithRSAEncryption)?", alg[0])
    require(match)
    pub = Path(folder) / "public"
    sig = Path(folder) / "signature"
    pub.write_bytes(public)
    sig.write_bytes(der[offset + size + 1:])
    openssl("dgst", "-sha" + match[1].decode(), "-verify", str(pub), "-signature", str(sig),
            data=der[start:start + header + length])


def resolves(name):
    try:
        return subprocess.run(["getent", "ahosts", name], capture_output=True, timeout=5).returncode == 0
    except (OSError, subprocess.SubprocessError):
        return False


def missing_name(leaf, names):
    sans = openssl("x509", "-noout", "-ext", "subjectAltName", data=leaf)
    dns = {n.decode("ascii").lower() for n in re.findall(rb"DNS:([*a-zA-Z0-9.-]+)(?=,|\s|$)", sans)}
    for name in names:
        name = name.lower()
        # A wildcard never stands directly below a top-level domain.
        if name not in dns and (name.count(".") < 2 or "*." + name.partition(".")[2] not in dns):
            return name
    return None


def validate(chain, key, names, expected):
    require(len(chain) <= 1_500_000 and len(key) <= 32768 and KEY.fullmatch(key))
    parts = list(CERT.finditer(chain))
    require(1 <= len(parts) <= 10 and b"".join(m[0] for m in parts) == chain)
    require(len(set(m[1] for m in parts)) == len(parts))
    for block, kind in [(m, "x509") for m in parts] + [(KEY.fullmatch(key), "pkcs8")]:
        raw = base64.b64decode(block[1].replace(b"\n", b""), validate=True)
        args = ["-topk8", "-nocrypt"] if kind == "pkcs8" else []
        require(openssl(kind, *args, "-outform", "DER", data=block[0]) == raw)
    leaf = parts[0][0]
    require(fingerprint(leaf) == expected)
    public = openssl("x509", "-pubkey", "-noout", data=leaf)
    require(public == openssl("pkey", "-pubout", "-passin", "pass:", data=key))
    openssl("pkey", "-check", "-noout", "-passin", "pass:", data=key)
    text = openssl("pkey", "-pubin", "-text", "-noout", data=public)
    bits = re.search(rb"Public-Key: \((\d+) bit\)", text)
    require((bits and b"Modulus:" in text and int(bits[1]) >= 2048) or
            re.search(rb"ASN1 OID: (prime256v1|secp384r1)\n", text))
    openssl("x509", "-checkend", "86400", "-noout", data=leaf)
    usage = openssl("x509", "-noout", "-ext", "keyUsage", data=leaf)
    require(b"Key Usage" not in usage or b"Digital Signature" in usage)
    extended = openssl("x509", "-noout", "-ext", "extendedKeyUsage", data=leaf)
    require(b"Extended Key Usage" not in extended or b"TLS Web Server Authentication" in extended
            or b"Any Extended Key Usage" in extended)
    require(missing_name(leaf, names) is None)
    # Public certificates only. Verify each adjacent signature as well as the
    # whole path (including constraints). Never follow AIA links.
    with tempfile.TemporaryDirectory() as folder:
        paths = []
        for i, block in enumerate(parts):
            path = Path(folder) / str(i)
            path.write_bytes(block[0])
            paths.append(str(path))
        trust = []
        if len(paths) == 1:
            subject = openssl("x509", "-noout", "-subject", "-issuer", data=leaf).splitlines()
            if subject[0].partition(b"=")[2] == subject[1].partition(b"=")[2]:
                check_self_signature(leaf, public, folder)
                trust = ["-trusted", paths[0], "-partial_chain"]
        else:
            for i, issuer in enumerate(paths[1:]):
                openssl("verify", "-partial_chain", "-trusted", issuer, paths[i])
            trust = ["-trusted", paths[-1], "-partial_chain", "-check_ss_sig"]
            for issuer in paths[1:-1]:
                trust.extend(["-untrusted", issuer])
        purpose = [] if b"Any Extended Key Usage" in extended else ["-purpose", "sslserver"]
        for name in names:
            openssl("verify", *trust, *purpose, "-verify_hostname", name, paths[0])


def probe(name, port, authority=None):
    # Check internal leaves against Caddy’s local CA. Uploaded leaves are
    # matched separately against the requested or previous SHA-256 digest.
    ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    if authority:
        ctx.load_verify_locations(cadata=authority)
    else:
        ctx.check_hostname = False
        ctx.verify_mode = ssl.CERT_NONE
    with socket.create_connection(("127.0.0.1", port), timeout=3) as sock:
        with ctx.wrap_socket(sock, server_hostname=name) as tls:
            return hashlib.sha256(tls.getpeercert(binary_form=True)).hexdigest()


class Installer:
    def __init__(self, root, step=lambda name: None):
        self.root, self.step = root, step
        self.private = root / ".updater"
        self.exchange = root / "update"
        self.certs = root / "certs"
        self.selector = self.certs / "active"
        self.journal = self.private / "certificate-journal"
        self.busy = self.exchange / "certificate-busy"
        self.result = self.exchange / "certificate-result.json"
        self.env = env_file(root)
        settings = {}
        for line in self.env.read_text().splitlines():
            key, _, value = line.partition("=")
            if canonical(key).startswith("STYRIMP_"):
                settings[key] = value.strip("'")
        settings = normalized(settings)
        self.names = [settings.get("STYRIMP_HOSTNAME", "")]
        self.external = settings.get("STYRIMP_EXTERNAL_HOSTNAME", "")
        self.customer = settings.get("STYRIMP_CUSTOMER_HOSTNAME", "").lower()
        self.names.extend(name for name in (self.external, self.customer) if name)
        self.port = int(settings.get("STYRIMP_HTTPS_PORT", 443))
        self.initial = {v: k for k, v in DIRECTIVES.items()}.get(settings.get("STYRIMP_TLS", "internal"))
        require(self.initial)
        require(Path(settings.get("STYRIMP_CERT_DIR", self.certs)) == self.certs)

    def active(self):
        slot = self.selector.read_text().strip() if self.selector.exists() else self.initial
        require(slot in DIRECTIVES)
        return slot

    def files(self, slot):
        require(slot in ("legacy", "a", "b"))
        base = self.certs / ("tls" if slot == "legacy" else slot)
        return base.with_suffix(".crt"), base.with_suffix(".key")

    def saved(self, slot):
        if slot == "internal":
            return None
        cert, key = self.files(slot)
        ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER).load_cert_chain(cert, key, password=b"")
        return fingerprint(cert.read_bytes())

    def publish(self):
        instance = self.private / "certificate-instance"
        if not instance.exists():
            replace(instance, str(uuid.uuid4()).encode())
        try:
            saved = self.saved(self.active())
        except (OSError, ValueError, subprocess.SubprocessError):
            # An unreadable pair must block API replacement and still allow
            # the terminal receipt and SSH repair. Only internal TLS uses null.
            saved = ""
        save(self.exchange / "certificate-host.json",
             dict(instanceId=str(uuid.UUID(instance.read_text())), hostname=self.names[0],
                  externalHostname=self.external, customerHostname=self.customer,
                  port=self.port, savedFingerprint=saved), 0o640)
        return saved

    def switch(self, slot):
        require(slot in DIRECTIVES)
        replace(self.selector, (slot + "\n").encode())
        self.step("selector")
        # The selector is authoritative, even if power is lost before this mirror.
        lines = [line for line in self.env.read_text().splitlines() if canonical(line.partition("=")[0]) != "STYRIMP_TLS"]
        lines.append("STYRIMP_TLS='" + DIRECTIVES[slot] + "'")
        replace(self.env, ("\n".join(lines) + "\n").encode())
        self.step("environment")

    def reload(self, recover_stopped=False):
        command = ["bash", str(self.root / "current/deploy/certificate-reload.sh")]
        if recover_stopped:
            command.append("recover-stopped")
        subprocess.run(command,
                       stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
                       check=True, timeout=30)

    def served(self, name):
        return probe(name, self.port)

    def internal_digest(self):
        # Caddy can issue a different leaf per SNI name. Verify each against its own CA.
        for attempt in range(10):
            try:
                result = subprocess.run(["bash", str(self.root / "current/deploy/certificate-reload.sh"), "authority"],
                                        stdin=subprocess.DEVNULL, capture_output=True, check=True, timeout=5)
                authority = result.stdout.decode("ascii")
                require(authority and len(authority) < 32768)
                return [probe(name, self.port, authority) for name in self.names][0]
            except (OSError, ValueError, subprocess.SubprocessError):
                if attempt == 9:
                    raise
                time.sleep(1)

    def confirmed(self, digest, all_names=False):
        for attempt in range(5):
            try:
                if all(self.served(name) == digest for name in (self.names if all_names else self.names[:1])):
                    return True
            except OSError:
                pass
            if attempt < 4:
                time.sleep(1)
        return False

    def finish(self, record, state, code):
        if record["requestId"] or (self.exchange / "certificate-host.json").exists():
            saved = self.publish()
            if state == "restored" and saved not in (None, record["previous"]):
                state, code = "failed", "RESTORE_FAILED"
        if record["requestId"]:
            result = dict(requestId=record["requestId"], state=state, code=code)
            if record["new"] == "internal" and state == "installed":
                result["fingerprint"] = record["fingerprint"]
            save(self.result, result, 0o640)
        self.step("result")
        # Never discard the fallback before the outcome is durable.
        if state != "failed":
            retired = record["old"] if state == "installed" else record["new"]
            if retired != "internal" and retired != self.active():
                for path in self.files(retired):
                    path.unlink(missing_ok=True)
                    path.with_name(path.name + ".new").unlink(missing_ok=True)
                sync(self.certs)
        self.step("retire")
        self.journal.unlink(missing_ok=True)
        sync(self.private)
        self.busy.unlink(missing_ok=True)
        sync(self.exchange)
        return state

    def restore(self, record, code):
        record.update(restore=code)
        save(self.journal, record)
        self.step("restore")
        self.switch(record["old"])
        try:
            self.reload()
        except (OSError, subprocess.SubprocessError):
            pass
        self.step("reload-old")
        if self.confirmed(record["previous"]):
            return self.finish(record, "restored", code)
        return self.finish(record, "failed", "RESTORE_FAILED")

    def recover(self):
        record = json.loads(self.journal.read_bytes())
        if self.result.exists() and record["requestId"]:
            result = json.loads(self.result.read_bytes())
            if result["requestId"] == record["requestId"]:
                if result.get("fingerprint"):
                    record["fingerprint"] = result["fingerprint"]
                return self.finish(record, result["state"], result["code"])
        if not record.get("restore") and self.active() == record["old"]:
            # Nothing was switched. Do not reload a possibly changed file
            # before the interrupted request has even passed its preconditions.
            state = "restored" if self.confirmed(record["previous"]) else "failed"
            return self.finish(record, state, "INTERRUPTED")
        if not record.get("restore") and self.active() == record["new"]:
            try:
                digest = self.saved(record["new"])
                if record["new"] == "internal":
                    record["fingerprint"] = self.internal_digest()
                    self.switch("internal")
                    return self.finish(record, "installed", "")
                if digest and (not record["fingerprint"] or digest == record["fingerprint"]) and self.confirmed(digest, True):
                    self.switch(record["new"])
                    return self.finish(record, "installed", "")
            except (OSError, ValueError, subprocess.SubprocessError):
                pass
        return self.restore(record, record.get("restore", "INTERRUPTED"))

    def install(self, item, manual=False):
        old = self.active()
        new = ("b" if old == "a" else "a") if item["chain"] else "internal"
        record = dict(old=old, new=new, requestId=item["requestId"], previous=item["expectedFingerprint"],
                      fingerprint=item["fingerprint"])
        save(self.journal, record)
        self.step("journal")
        code = "WRITE_FAILED"
        try:
            if not manual:
                require(self.names[0] and 0 < self.port <= 65535)
                if new == "internal":
                    require(item.get("mode") == "internal" and old != "internal")
                else:
                    validate(item["chain"].encode(), item["key"].encode(), self.names, item["fingerprint"])
            self.step("validated")
            if new != "internal":
                cert, key = self.files(new)
                replace(cert, item["chain"].encode())
                self.step("certificate")
                replace(key, item["key"].encode())
                self.step("key")
                require(self.saved(new) == record["fingerprint"])
            # Repeat the precondition under the installation lock immediately
            # before switching. Never overwrite an out-of-band change.
            if not manual:
                require(self.saved(old) in (None, record["previous"]))
                require(self.served(self.names[0]) == record["previous"])
            self.step("checked")
            self.switch(new)
            code = "LISTENER_CHECK_FAILED"
            if manual and not record["previous"]:
                self.reload(recover_stopped=True)
            else:
                self.reload()
            self.step("reload")
            if new == "internal":
                record["fingerprint"] = self.internal_digest()
            else:
                require(self.confirmed(record["fingerprint"], True))
            self.step("confirmed")
        except Exception:
            if self.active() == old:
                if self.confirmed(record["previous"]):
                    return self.finish(record, "restored", code)
                return self.finish(record, "failed", "INTERRUPTED")
            return self.restore(record, code)
        return self.finish(record, "installed", "")

    def run(self):
        manual = self.private / "manual-certificate"
        if manual.exists():
            discard(manual)
        if self.journal.exists():
            self.recover()
        replace(self.busy, b"")
        try:
            item = claim(self.exchange / "inbox", self.private)
            if item:
                if self.result.exists() and json.loads(self.result.read_bytes())["requestId"] == item["requestId"]:
                    return
                self.install(item)
        finally:
            if not self.journal.exists():
                self.busy.unlink(missing_ok=True)
                sync(self.exchange)

    def manual(self, mode):
        require(not self.journal.exists())
        try:
            current = self.served(self.names[0])
        except OSError:
            # SSH recovery may be needed because Caddy cannot start at all.
            current = ""
        chain, key, digest = "", "", ""
        if mode != "internal":
            folder = self.private / "manual-certificate"
            chain = (folder / "tls.crt").read_text()
            key = (folder / "tls.key").read_text()
            if self.customer:
                missing = missing_name(chain.encode(), self.names)
                if missing:
                    sys.exit(f"Certificate does not cover {missing}. Include it in the DNS names.")
            digest = fingerprint(chain.encode())
        require(self.install(dict(requestId=None, chain=chain, key=key, expectedFingerprint=current,
                                  fingerprint=digest), manual=True) == "installed")


def main():
    os.umask(0o077)
    root = install_root()
    if len(sys.argv) > 1:
        # The installer and certificate.sh already hold the lock.
        if sys.argv[1:] == ["init"]:
            Installer(root).publish()
        elif sys.argv[1:] in (["internal"], ["pem"], ["pfx"]):
            Installer(root).manual(sys.argv[1])
        else:
            raise ValueError()
        return
    with (root / ".updater/lock").open("a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        require(not (root / ".updater/journal").exists())
        require(not (root / ".updater/settings-journal").exists())
        require(not (root / ".updater/backup-journal").exists())
        require(not (root / ".updater/restore-journal").exists())
        Installer(root).run()


if __name__ == "__main__":
    try:
        main()
    except Exception:
        sys.exit("Certificate change did not finish. Check Caddy and the recovery instructions in INSTALL.md.")
