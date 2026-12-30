"""STYRIMP guest installation and maintenance entry points."""
import argparse
import base64
import collections
import contextlib
import fcntl
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import signal
import subprocess
import sys
import tempfile
import threading
import urllib.parse

DEPLOY = Path(__file__).resolve().parent
sys.path.insert(0, str(DEPLOY))
import certificate
import guest
import images
import questions as q
from questions import Problem
from setup_answers import Draft
from updater import INSTALLED, env_file, install_root, normalized

SOURCE = DEPLOY.parent
ROOT = install_root()
ENV = env_file(ROOT)
PROJECT = ENV.stem
PRIVATE = ROOT / ".updater"
JOURNAL = PRIVATE / "install-journal"
CURRENT = ROOT / "current"
REMOVED = PRIVATE / "removed"
EXCLUDED = PRIVATE / "excluded-files"
# Outside the journal, so that a plain uninstall keeps it.
REFUSED = PRIVATE / "refused-apps"
DELETING = ROOT / ".deleting"
DETAILS = PRIVATE / "failure-private.log"
LOCKS = []
UNINSTALL = guest.command(ROOT, "uninstall")
INSTALL = guest.command(ROOT, "install")
UPDATE = guest.command(ROOT, "update")
STATUS = guest.command(ROOT, "status")
PHASES = ("configuration", "Docker packages", "release copy", "build", "start", "readiness", "systemd")
HINTS = ("Check destination space and permissions.", "Check package sources and local Docker.",
         "Check the extracted release and free space.", "Check registry access, RAM and disk space.",
         "Check Docker, migrations and both ports.", "Check API, database, storage and web services.",
         "Check systemd and the guest helpers.")
STEP = "preflight"
# Only these fixed labels can be derived from arbitrary external output.
ERRORS = {"no space left": "disk full", "out of memory": "memory exhausted",
          "permission denied": "permission denied", "address already in use": "port occupied",
          "port is already allocated": "port occupied", "timeout": "timeout",
          "failed to resolve": "name resolution failed", "unauthorized": "registry authorization failed",
          "error": "error", "warning": "warning"}


def config(path=ENV):
    fields = {}
    for number, line in enumerate(path.read_text().splitlines(), 1):
        if line and not line.startswith("#"):
            key, sep, value = line.partition("=")
            if not sep or not re.fullmatch("'[^']*'", value) or key in fields:
                raise Problem(f"Fix {path} line {number}. Use KEY='value' once per setting.")
            fields[key] = value[1:-1]
    return normalized(fields)


def safe_root():
    raw = os.environ.get("STYRIMP_INSTALL_ROOT", os.environ.get("SKYE_INSTALL_ROOT", str(ROOT)))
    if not raw or not ROOT.is_absolute() or len(ROOT.parts) < 3:
        raise Problem(f"Invalid STYRIMP_INSTALL_ROOT {raw!r}. Use a dedicated absolute path such as /opt/styrimp.")
    if not re.fullmatch("/[a-zA-Z0-9._/-]+", raw) or raw != str(ROOT):
        raise Problem(f"Invalid path {raw!r}. Use letters, numbers, dots, dashes and underscores without a trailing slash.")
    if ROOT.resolve() != ROOT:
        raise Problem(f"{ROOT} contains a link or parent reference. Specify the physical directory.")
    if ROOT.is_relative_to(SOURCE) or (ROOT in SOURCE.parents and SOURCE != CURRENT.resolve()):
        raise Problem(f"{ROOT} overlaps {SOURCE}. Extract the release outside the installation.")
    for path in (PRIVATE, PRIVATE / "lock", JOURNAL, ENV, ROOT / "certs", ROOT / "backups",
                 ROOT / "releases", ROOT / "update", ROOT / "update/work.lock", REMOVED, DELETING):
        if path.is_symlink():
            raise Problem(f"Unexpected link at {path}. Verify the path before continuing.")
    if CURRENT.is_symlink() and (CURRENT.resolve().parent != ROOT / "releases" or
                                 not re.fullmatch(INSTALLED, CURRENT.resolve().name)):
        raise Problem(f"Check {CURRENT}. It must point to a version under {ROOT}/releases.")


def journals():
    return [name for name in ("journal", "settings-journal", "certificate-journal",
                              "backup-journal", "restore-journal", "install-journal") if (PRIVATE / name).exists()]


@contextlib.contextmanager
def locked():
    with (PRIVATE / "lock").open("a") as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise Problem(f"Another operation holds {PRIVATE}/lock. Wait for it to finish or close the open setup.")
        # Data deletion removes the lock file. A lock on the removed file protects nothing.
        if not (PRIVATE / "lock").exists() or not os.path.samestat(os.fstat(lock.fileno()), (PRIVATE / "lock").stat()):
            raise Problem("Installation state changed. Check status and retry.")
        LOCKS.append(lock.fileno())
        try:
            yield
        finally:
            LOCKS.clear()


def cleanup():
    for path in PRIVATE.iterdir():
        if (re.fullmatch(r"(install|release)-[a-z0-9_]{8}", path.name)
                and not path.is_symlink() and path.is_dir()):
            shutil.rmtree(path)


def progress(done):
    elapsed = 0
    while not done.wait(20):
        elapsed += 20
        print(f"Building images — {elapsed} seconds elapsed.", flush=True)


def shell(command, *args):
    return ["bash", "-euo", "pipefail", "-c", '. "$1/lib.sh"; shift; ' + command, "guest", str(DEPLOY), *args]


def classify(data):
    counts = collections.Counter()
    for line in data.lower().splitlines():
        for pattern, label in ERRORS.items():
            if pattern.encode() in line:
                counts[label] += 1
                break
    return counts


def spellings(value):
    # The same value in a web address, in JSON and in JSON as .NET writes it.
    return {value, urllib.parse.quote(value), urllib.parse.quote(value, safe=""), json.dumps(value)[1:-1],
            re.sub(r"""["&'+<>`]|[^\x20-\x7e]""", lambda c: f"\\u{ord(c[0]):04X}", value.replace("\\", "\\\\"))}


def redact(data, values):
    hidden = {spelling for key, value in values if value and (
        key.endswith(("SECRET", "PASSWORD", "_KEY", "_TOKEN")) or len(value) >= 5 and value not in ("true", "false"))
        for spelling in spellings(value)}
    for value in sorted(hidden, key=len, reverse=True):
        data = data.replace(value.encode(), b"[redacted]")
    return data


def restore_output(first):
    # Filter before writing anything, even on failure. Keep the same bounded tail as setup.
    # A mistake in the settings file must not end a restore, so read every value that could be a secret.
    path = PRIVATE / "restore-private.log"
    pairs = [line.partition("=") for line in ENV.read_text(errors="surrogateescape").splitlines() if not line.startswith("#")]
    values = [(key.strip(), value.strip().strip("'\"")) for key, _, value in pairs]
    tail = collections.deque(maxlen=80)
    while line := sys.stdin.buffer.readline(65536):
        if len(line) == 65536 and not line.endswith(b"\n"):
            while line and not line.endswith(b"\n"):
                line = sys.stdin.buffer.readline(65536)
            line = b"[line too long]\n"
        tail.append(redact(line, values)[-4096:])
    previous = b"PRIVATE - DO NOT SHARE\n" if first or not path.exists() else path.read_bytes()
    certificate.replace(path, previous + b"".join(tail))


def run(*args):
    # Never relay uncontrolled Docker, package-manager or systemd output.
    counts = collections.Counter()
    tail = collections.deque(maxlen=80)
    done = threading.Event()
    with subprocess.Popen(args, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                          start_new_session=True, pass_fds=tuple(LOCKS)) as result:
        if STEP == "build":
            threading.Thread(target=progress, args=(done,), daemon=True).start()
        try:
            for line in result.stdout:
                tail.append(line[-4096:])
                counts.update(classify(line))
            result.wait()
        except KeyboardInterrupt:
            # Signal the entire command, including the Docker CLI below Bash.
            with contextlib.suppress(ProcessLookupError):
                os.killpg(result.pid, LAST_SIGNAL)
            result.communicate()
            raise
        finally:
            done.set()
    if result.returncode:
        data = b"".join(tail) or b"The command produced no output.\n"
        if STEP in ("start", "readiness"):
            logs = guest.output(*shell("compose logs --no-color --tail 60 migrate api web caddy"))
            data += b"\nService logs\n" + (logs or "No service output available.").encode()
        data = redact(data, config().items() if ENV.exists() else [])
        certificate.replace(DETAILS, b"PRIVATE - DO NOT SHARE\n" + data)
        print(f"Private command output (do not share): {DETAILS}", file=sys.stderr)
    if result.returncode in (130, -signal.SIGINT):
        raise KeyboardInterrupt
    if result.returncode:
        reason = ", ".join(counts)
        raise Problem(f"Command exited {result.returncode}" + (f" ({reason})" if reason else "") + ".")


def phase(name):
    global STEP
    STEP = name
    certificate.replace(JOURNAL / "phase", name.encode())
    print(f"Installing — {name}", flush=True)


def save_answers(a, version, excluded):
    # Publish a single directory containing the phase and all generated material.
    # After publication recovery only moves these files, never generates keys.
    files = q.certificate(a)
    values = {k: v for k, v in a.items() if not k.startswith("STYRIMP_TLS_")}
    values.update(STYRIMP_VERSION=version, STYRIMP_PUBLIC_URL=q.address(a), STYRIMP_CERT_DIR=str(ROOT / "certs"),
                  STYRIMP_TLS=certificate.DIRECTIVES["legacy" if files else "internal"],
                  POSTGRES_DB="styrimp", POSTGRES_USER="styrimp", POSTGRES_PASSWORD=secrets.token_hex(24),
                  AUTH_SECRET=base64.b64encode(secrets.token_bytes(33)).decode(),
                  CLIENT_SECRETS_ENCRYPTION_KEY=a[q.KEY] or base64.b64encode(secrets.token_bytes(32)).decode())
    files[ENV.name] = "".join(f"{key}='{value}'\n" for key, value in values.items()).encode()
    files["phase"] = b"configuration"
    files["exclude"] = json.dumps(excluded).encode()
    staging = Path(tempfile.mkdtemp(dir=PRIVATE, prefix="install-"))
    for name, data in files.items():
        certificate.replace(staging / name, data)
    staging.rename(JOURNAL)
    certificate.sync(PRIVATE)


def publish():
    for name in ("certs", "backups", "releases"):
        (ROOT / name).mkdir(exist_ok=True, mode=0o755 if name == "releases" else 0o700)
    for name in ("tls.crt", "tls.key", ENV.name):
        pending = JOURNAL / name
        target = ENV if name == ENV.name else ROOT / "certs" / name
        if pending.exists():
            if target.exists():
                raise Problem(f"Both {target} and {pending} exist. Verify the original before retrying {INSTALL}.")
            pending.rename(target)
            certificate.sync(target.parent)
    if not ENV.exists():
        raise Problem(f"Restore {ENV} from backup and retry {INSTALL}, or run {UNINSTALL}.")


def images_loaded(version):
    try:
        names = images.installed_tags(images.release_images(version, images.platform()), version)
    except (images.Problem, OSError, subprocess.SubprocessError):
        return False
    return guest.output("docker", "image", "inspect", "-f", "{{.Id}}", *names) is not None


def load_images(bundle, version):
    # In this process, so that the reason reaches the administrator.
    print(f"Verifying and loading {bundle}. This can take a few minutes.", flush=True)
    try:
        target = images.platform()
        images.load(bundle, version, target, images.release_images(version, target), False)
    except images.Problem as error:
        raise Problem(str(error))
    except subprocess.CalledProcessError as error:
        raise Problem(f"Docker {error.cmd[1]} failed. Check docker info and free disk space.")
    except images.DAMAGED:
        raise Problem(images.INVALID)


def copy_release(version):
    dest = ROOT / "releases" / version
    if not dest.exists():
        staging = Path(tempfile.mkdtemp(dir=PRIVATE, prefix="release-"))
        excluded = json.loads((JOURNAL / "exclude").read_text())
        run("tar", "-C", str(SOURCE), "--no-wildcards", *["--exclude=./" + p for p in excluded],
            "--wildcards", "--exclude=./.git", "--exclude=./.env", "--exclude=./answers.env",
            "--exclude=./.data", "--exclude=styrimp-images-*.tar.gz*", "--exclude=*/node_modules", "--exclude=*/bin", "--exclude=*/obj",
            "-cf", str(staging / "source.tar"), ".")
        tree = staging / "tree"
        tree.mkdir()
        run("tar", "-C", str(tree), "--no-same-owner", "-xf", str(staging / "source.tar"))
        run("chmod", "-R", "go+rX", str(tree))
        run("sync", "-f", str(tree))
        tree.rename(dest)
        certificate.sync(dest.parent)
        shutil.rmtree(staging)
    if dest.is_symlink() or not (dest / "deploy/docker-compose.yml").is_file():
        raise Problem(f"Missing or unsafe {dest}/deploy/docker-compose.yml. Run {UNINSTALL} and reinstall from a verified archive.")
    if not CURRENT.is_symlink():
        CURRENT.symlink_to("releases/" + version)
    if CURRENT.resolve() != dest:
        raise Problem(f"{CURRENT} does not point to {dest}. Run {STATUS} and verify the release before retrying.")
    run(*shell("prepare_exchange"))


def install(args):
    # A retry decides from saved state. Hold the lock from the first read until the services run,
    # so that no other setup or removal can change that state in between.
    resume = JOURNAL.is_dir() or REMOVED.exists()
    held = resume and not args.check
    with locked() if held else contextlib.nullcontext():
        setup(args, resume, contextlib.nullcontext if held else locked)


def setup(args, resume, lock):
    global STEP
    version = (SOURCE / "VERSION").read_text().strip()
    if not re.fullmatch(INSTALLED, version):
        raise Problem("Invalid VERSION. Extract the verified release.")
    if DELETING.exists():
        raise Problem(f"Deletion stopped at {DELETING}. Run {UNINSTALL} --delete-data.")
    retained = REMOVED.exists()
    # Another run finished a step since the lock was chosen. This run holds the wrong lock for the new state.
    if resume != (JOURNAL.is_dir() or retained):
        raise Problem("Installation state changed. Check status and retry.")
    if args.prepare and resume:
        raise Problem(f"Setup already has a saved configuration. Run {INSTALL} to resume.")
    previous = "release copy"
    saved_bundle = Path((JOURNAL / "images").read_text()) if (JOURNAL / "images").is_file() else None
    bundle = args.images.resolve() if args.images else None
    if resume:
        pending = JOURNAL / ENV.name
        if not pending.exists() and not ENV.exists():
            raise Problem(f"Missing {ENV}. Restore it from backup or run {UNINSTALL}.")
        saved_path = pending if pending.exists() else ENV
        answers = config(saved_path)
        saved = answers.copy()
        if args.config:
            print(f"attention  Ignoring {args.config.resolve()}. Using saved answers.")
        old = answers.get("STYRIMP_VERSION")
        if old != version:
            raise Problem(f"Saved version {old}, running {version}. Reinstall {old} first, then use "
                          f"{UPDATE} for a newer release. To remove it run {UNINSTALL}.")
        if JOURNAL.exists():
            previous = (JOURNAL / "phase").read_text()
            if previous not in PHASES:
                raise Problem(f"Unknown phase in {JOURNAL}. Inspect it or run {UNINSTALL}.")
        if PHASES.index(previous) > PHASES.index("build") and (args.build or (bundle and bundle != saved_bundle)
                or (saved_bundle and not images_loaded(version))):
            previous = "build"
        print("Resuming from", previous, "with the saved configuration and keys.")
        print("Console", answers["STYRIMP_PUBLIC_URL"])
        print("Caddy publishes HTTP and HTTPS on all guest interfaces.")
        print("Device changes", answers["DEVICES_PROVIDER_WRITES_ENABLED"],
              " | Background jobs", answers["BACKGROUND_JOBS_ENABLED"])
        print(f"To discard incorrect answers run {UNINSTALL} --delete-data. This erases live data.")
    elif ENV.exists():
        answers = config()
        print(f"STYRIMP {answers.get('STYRIMP_VERSION')} is installed at {answers.get('STYRIMP_PUBLIC_URL')}.\n"
                      f"Check with {STATUS}. Update with {UPDATE} from a newer release.\n"
                      f"For removal run {UNINSTALL}. For failed legacy builds run {UNINSTALL} --delete-data "
                      "only after verifying backups. This erases live data.")
        sys.exit(1)
    else:
        if args.config and not args.config.is_file():
            raise Problem(f"Cannot find {args.config.resolve()}. Correct the --config path.")
        answers = q.read_answers(args.config) if args.config else {}
    if not args.build and not bundle:
        bundle = saved_bundle
    print("STYRIMP", version)
    blocked, adding = guest.check(ROOT, answers, args.install_docker, resume, args.check, args.non_interactive,
                                  resume and PHASES.index(previous) >= PHASES.index("start"), bundle, version, args.prepare)
    check_journals()
    if blocked:
        raise Problem("Correct the blocked checks above and retry: " + ", ".join(blocked))
    if args.check:
        return
    STEP = "review"
    draft = None if args.config or args.non_interactive else Draft(ROOT, version)
    if not resume:
        if draft:
            draft.start(args.prepare)
        if args.prepare:
            q.prepare(answers, draft, args.advanced)
            options = [arg for arg in sys.argv[2:] if arg != "--prepare"]
            print("After registration run", guest.command(ROOT, "install", *options))
            return
        if not q.wizard(answers, ROOT, version, adding, args.non_interactive, bundle, draft, args.advanced):
            if draft:
                draft.discard()
            print("Cancelled. No installation changes made.")
            return
    elif adding:
        q.docker_review()
        if not args.non_interactive and input("Install Docker as shown? Type yes [no]: ") != "yes":
            print("Cancelled. The unfinished installation remains unchanged.")
            return
    # A refusal outlives a failed run. The next one may not reach Microsoft and must not forget it.
    refused_apps = None
    if retained or (JOURNAL / "retained").exists():
        refused_apps = json.loads(REFUSED.read_text()) if REFUSED.exists() else {}
    if resume:
        if not q.check_credentials(answers, args.non_interactive, resume=True, retained_refusals=refused_apps):
            print("Cancelled. Saved answers are unchanged. Run setup again to resume.")
            return
    STEP = "configuration"
    if not ROOT.exists():
        ROOT.mkdir(parents=True, mode=0o755)
        ROOT.chmod(0o755)
    PRIVATE.mkdir(exist_ok=True, mode=0o700)
    PRIVATE.chmod(0o700)
    with lock():
        cleanup()
        if DELETING.exists():
            raise Problem(f"Deletion stopped at {DELETING}. Run {UNINSTALL} --delete-data.")
        if resume != (JOURNAL.is_dir() or REMOVED.exists()) or (not resume and ENV.exists()) or set(journals()) - {"install-journal"}:
            raise Problem("Installation state changed. Check status and retry.")
        # The apps were checked with these answers. An administrator may have edited the file since.
        if resume and (not saved_path.exists() or config(saved_path) != saved):
            raise Problem("Saved answers changed. Restart setup to check the latest values.")
        if resume and saved != answers:
            lines = saved_path.read_text().splitlines()
            for i, line in enumerate(lines):
                key = line.partition("=")[0]
                if key in answers and answers[key] != saved[key]:
                    lines[i] = f"{key}='{answers[key]}'"
            # Older interrupted installations have no expiry fields yet.
            for key in q.FIELDS:
                if key.endswith("_CLIENT_SECRET_EXPIRY") and key not in saved and answers.get(key):
                    lines.append(f"{key}='{answers[key]}'")
            certificate.replace(saved_path, ("\n".join(lines) + "\n").encode())
        if refused_apps is not None:
            certificate.replace(REFUSED, json.dumps(refused_apps).encode())
        if retained or not resume:
            (PRIVATE / "units-installed").unlink(missing_ok=True)
        if retained:
            if not JOURNAL.exists():
                staging = Path(tempfile.mkdtemp(dir=PRIVATE, prefix="install-"))
                certificate.replace(staging / "phase", b"release copy")
                certificate.replace(staging / "retained", b"yes")
                excluded = json.loads(EXCLUDED.read_text()) if EXCLUDED.exists() else []
                if args.config and args.config.resolve().is_relative_to(SOURCE):
                    excluded.append(str(args.config.resolve().relative_to(SOURCE)))
                certificate.replace(staging / "exclude", json.dumps(excluded).encode())
                staging.rename(JOURNAL)
                certificate.sync(PRIVATE)
            REMOVED.unlink()
        if not resume:
            excluded = []
            for path in (args.config, *(answers.get(k) for k in (q.CERT, q.PRIVATE, q.PFX))):
                if path and Path(path).resolve().is_relative_to(SOURCE):
                    excluded.append(str(Path(path).resolve().relative_to(SOURCE)))
            save_answers(answers, version, excluded)
            previous = "configuration"
        # Also after --prepare followed by an unattended run, and after a power loss at this point.
        Draft(ROOT).discard()
        if previous == "build":
            certificate.replace(JOURNAL / "phase", b"build")
        if bundle:
            certificate.replace(JOURNAL / "images", str(bundle).encode())
        elif args.build:
            (JOURNAL / "images").unlink(missing_ok=True)
            certificate.sync(JOURNAL)
        publish()
        (ROOT / "releases").chmod(0o755)
        a = config()
        if adding:
            if PHASES.index(previous) <= PHASES.index("Docker packages"):
                phase("Docker packages")
            else:
                # The journal keeps the later phase: volumes may exist, so removal still needs Docker.
                STEP = "Docker packages"
                print("Installing — Docker packages", flush=True)
            run(*shell('. "$1/install-docker.sh"; install_docker; require_docker', str(DEPLOY)))
            if not guest.local_engine() or not guest.project_matches(ROOT, fresh=not (JOURNAL / "retained").exists()):
                raise Problem(f"Cannot confirm {PROJECT} ownership for {ROOT}. Run docker compose ls and docker volume ls before retrying {INSTALL}.")
        if args.build:
            try:
                images.cleanup_imports()
            except images.Problem as error:
                raise Problem(str(error)) from error
            except (OSError, subprocess.SubprocessError) as error:
                raise Problem(f"Cannot clean up interrupted image imports. Check Docker and retry {INSTALL} --build.") from error
        if PHASES.index(previous) <= PHASES.index("release copy"):
            phase("release copy")
            copy_release(version)
        if PHASES.index(previous) <= PHASES.index("build"):
            phase("build")
            if bundle:
                load_images(bundle, version)
            else:
                print("Downloading images and packages. The first build can take several minutes.", flush=True)
                run(*shell("compose build --pull"))
        # Uninstall removes current and the image may need rebuilding. Only the
        # matching release can check retained replacements, before migrations.
        if refused_apps:
            STEP = "retained app check"
            for prefix, (reason, *_) in refused_apps.items():
                app = q.APPS[prefix][0]
                if guest.output(*shell('app_metadata active-replacement "$1"', prefix + "CLIENT_SECRET"), timeout=60) != "active":
                    raise Problem(f"{prefix}CLIENT_ID — {reason} Cannot verify an active replacement for {app}. "
                                  f"If the saved ID is wrong, correct it in {ENV}. Otherwise "
                                  "restore the original registration or the matching credential volume and encryption key. "
                                  "See docs/INSTALL.md before retrying.")
                print(f"attention  Microsoft refused the original {app} registration. Using the saved replacement.")
        if not bundle and (JOURNAL / "retained").exists():
            run(*shell('ensure_runtime_images "$STYRIMP_INSTALL_ROOT/current"'))
        phase("start")
        run(*shell("compose up -d --no-build --pull never" if bundle else "compose up -d"))
        phase("readiness")
        try:
            run(*shell('wait_ready "$STYRIMP_INSTALL_ROOT/current" 300'))
        except Problem:
            failed = []
            for name, url in (("api", "http://api:8080/health/ready"), ("web", "http://web:3000/login")):
                if guest.output(*shell(f"compose exec -T caddy wget -T 4 -qO /dev/null {url}")) is None:
                    failed.append(f"{name} ({service_state(name)})")
            raise Problem(f"Readiness timed out for {', '.join(failed) or 'intermittent API or web access'}. "
                          f"Run {STATUS}.")
        phase("systemd")
        run(*shell("install_updater"))
        DETAILS.unlink(missing_ok=True)
        EXCLUDED.unlink(missing_ok=True)
        REFUSED.unlink(missing_ok=True)
        if (PRIVATE / "installed").is_dir():
            shutil.rmtree(PRIVATE / "installed")
        JOURNAL.rename(PRIVATE / "installed")
        certificate.sync(PRIVATE)
    print("Machine installed. Local API and web ready.")
    print(f"Save a protected copy of {ENV} off this machine now.")
    print("If setup generated the encryption key, this file holds its only copy.")
    if not (PRIVATE / "installed/retained").exists():
        print("Daily backups are off. Turn them on in Settings > Backups.")
    else:
        print("Check the daily backup schedule in Settings > Backups.")
    if a["STYRIMP_TLS"] == "internal":
        print("Lab TLS. Compare the CA SHA-256 fingerprint before trusting its public root.")
        prefix = "" if ROOT == Path("/opt/styrimp") else f"STYRIMP_INSTALL_ROOT={ROOT} "
        print(f"Fetch the public root: sudo {prefix}{ROOT}/current/deploy/certificate-reload.sh authority > styrimp-root.crt")
        fingerprint = guest.output(*shell("compose exec -T caddy cat /data/caddy/pki/authorities/local/root.crt | "
                                          "openssl x509 -noout -fingerprint -sha256"))
        print(fingerprint if fingerprint and re.fullmatch(r"(?i)sha256 fingerprint=[A-F0-9:]{95}", fingerprint)
              else "See docs/INSTALL.md for the guest fingerprint command.")
    show_connection(a["STYRIMP_PUBLIC_URL"])


# Read only the two dates. A client-credentials token or local readiness proves neither.
# Match the MSP proof and the persisted Partner Center checks used by Overview.
CONNECTION_QUERY = """staff_activation_query status <<'SQL'
BEGIN READ ONLY;
SET LOCAL statement_timeout = '5s';
SELECT
  (SELECT to_char(max(created_at) AT TIME ZONE 'UTC', 'YYYY-MM-DD')
   FROM audit_events WHERE action = 'staff_membership.confirmed' AND result = 'success'
     AND target_id IS NOT DISTINCT FROM nullif(:'generation', '')::uuid
     AND created_at >= coalesce(nullif(:'activated', '')::timestamptz, '-infinity'::timestamptz)
     AND created_at <= now() AND detail = jsonb_build_object('clientId', :'client'::uuid, 'tenantId', :'tenant'::uuid)),
  (SELECT to_char(max(read_at) AT TIME ZONE 'UTC', 'YYYY-MM-DD')
   FROM (SELECT pc_last_verified_at AS read_at FROM customers
         UNION ALL SELECT licenses_last_sync_success_at FROM customers
         UNION ALL SELECT e.created_at FROM audit_events e JOIN customers c ON c.id = e.customer_id
                   WHERE e.action = 'autopilot.partner_center_sync.completed' AND e.result = 'success') reads
   WHERE read_at <= now());
COMMIT;
SQL"""


def show_connection(url=""):
    # The metadata check starts a container. Never read another installation with the same project name.
    dates = guest.output(*shell(CONNECTION_QUERY), timeout=60) if guest.project_matches(ROOT) else None
    if dates is None or not re.fullmatch(r"(?:[0-9]{4}-[0-9]{2}-[0-9]{2})?\|(?:[0-9]{4}-[0-9]{2}-[0-9]{2})?", dates):
        print("Microsoft app status unavailable. Check the MSP switch, credential storage and database access, then run status again.")
        if url:
            print("Sign in as a partner directory member with Partner.Admin at", url.rstrip("/") + "/msp/login")
        return
    staff, partner = dates.split("|")
    if not staff:
        print("Waiting for first sign-in")
        print("Next, sign in as a partner directory member with Partner.Admin at", url.rstrip("/") + "/msp/login")
    elif not partner:
        print(f"Administrator signed in on {staff} UTC. Waiting for a saved Partner Center result.")
        print("Next, open Overview and add your first customer.")
    else:
        print(f"Microsoft apps connected. Administrator sign-in {staff} UTC, Partner Center read {partner} UTC.")


def service_state(service):
    state = guest.output(*shell('compose ps -a --format "{{.State}}" "$1"', service))
    return state if state in ("running", "exited", "created", "paused", "restarting", "dead", "removing") else "unavailable"


def check_journals():
    for name in journals():
        if name != "install-journal":
            raise Problem(f"Active journal {PRIVATE / name}. Follow recovery in {SOURCE}/docs/INSTALL.md first.")


def status(diagnostics):
    # STYRIMP_VERSION is the only configuration value that may enter the report.
    a = config() if ENV.exists() else {}
    version = a.get("STYRIMP_VERSION", "")
    report = {"version": version if re.fullmatch(INSTALLED, version) else "unknown",
              "unfinished": journals(), "services": {}, "readiness": "unavailable",
              "certificate expiry": "unavailable", "last backup dump": "none"}
    if REMOVED.exists():
        report["readiness"] = "uninstalled"
    if DELETING.exists():
        report["unfinished"].append("data deletion")
    if (JOURNAL / "phase").exists():
        name = (JOURNAL / "phase").read_text()
        report["install step"] = name if name in PHASES else "unknown"
        if (JOURNAL / "failure").exists():
            summary = (JOURNAL / "failure").read_text()
            report["observed"] = [label for label in ERRORS.values() if label in summary]
            if "Interrupted" in summary:
                report["observed"].append("interrupted")
    dumps = [p for p in (ROOT / "backups").glob("*-db-*.dump")
             if re.fullmatch(r"(?:styrimp|skye)-db-[0-9]{8}-[0-9]{6}\.dump", p.name) and not p.is_symlink() and p.is_file()]
    if dumps:
        report["last backup dump"] = max(p.stem[-15:] for p in dumps)
    if CURRENT.is_dir() and a and guest.local_engine():
        for service in ("postgres", "migrate", "api", "web", "caddy"):
            report["services"][service] = service_state(service)
        ready = guest.output(*shell("compose exec -T caddy wget -T 4 -qO /dev/null http://api:8080/health/ready && "
                                    "compose exec -T caddy wget -T 4 -qO /dev/null http://web:3000/login"))
        report["readiness"] = "local API and web ready" if ready is not None else "not ready"
        expiry = guest.output(*shell('openssl s_client -connect "127.0.0.1:$1" -servername "$2" </dev/null '
                                     '| openssl x509 -enddate -noout', a.get(q.HTTPS, ""), a.get(q.HOST, "")))
        if expiry and re.fullmatch(r"notAfter=[A-Z][a-z]{2} +[0-9]{1,2} [0-9:]{8} [0-9]{4} GMT", expiry):
            report["certificate expiry"] = expiry[9:]
    if not diagnostics:
        for key, value in report.items():
            if key == "services" and value:
                print("services")
                for name, state in value.items():
                    print(f"  {name:<10} {state}")
            else:
                print(key, value or "none")
            if key == "certificate expiry" and a.get("STYRIMP_TLS") == "internal" and CURRENT.is_dir():
                print("  Caddy renews the internal certificate automatically.")
        if report["services"] and not report["unfinished"] and not REMOVED.exists():
            if report["readiness"] == "local API and web ready":
                print("Machine installed")
            else:
                print("Showing saved Microsoft results only. Restore local services before signing in.")
            show_connection(a.get("STYRIMP_PUBLIC_URL", ""))
        return
    if not PRIVATE.is_dir():
        raise Problem(f"Missing {PRIVATE}. Run {INSTALL} --check.")
    with tempfile.NamedTemporaryFile(mode="w", dir=PRIVATE, prefix="diagnostics-", suffix=".json", delete=False) as bundle:
        json.dump(report, bundle, indent=2)
        print("Root-only redacted diagnostics", bundle.name)


def owned_units():
    units = []
    for name in guest.UNITS:
        path = guest.SYSTEM / name
        if path.is_symlink():
            raise Problem(f"Unexpected link at {path}. Verify unit ownership before removal.")
        if path.exists():
            reference = DEPLOY / name if name == "styrimp-settings.timer" else PRIVATE / name
            if (not reference.is_file() or reference.is_symlink() or path.read_bytes() != reference.read_bytes()
                    or (not name.endswith(".timer") and str(ROOT).encode() + b"/" not in path.read_bytes())):
                raise Problem(f"Unit {path} differs from {reference}. Verify ownership before removal.")
            units.append(path)
    return units


def release_dirs():
    return [p for p in (ROOT / "releases").glob("*")
            if re.fullmatch(INSTALLED, p.name.removesuffix(".previous")) and p.is_dir() and not p.is_symlink()]


def legacy_proof():
    # A generic current link and version number are common to many products.
    releases = release_dirs()
    for path in (ROOT / "releases").glob("*"):
        if path not in releases:
            raise Problem(guest.inspect_release(path))
    for path in releases:
        if not guest.proven_release(path):
            raise Problem(guest.inspect_release(path))
    certs = ROOT / "certs"
    if not releases and certs.is_dir() and any(certs.iterdir()):
        raise Problem(guest.inspect_release(certs))
    if CURRENT.is_symlink() and CURRENT.resolve() not in releases:
        raise Problem(f"Cannot verify {CURRENT}. Check STYRIMP_INSTALL_ROOT before removal.")
    return releases


def temporary_configs():
    for path in ROOT.iterdir():
        if path.is_symlink() or not path.is_file():
            continue
        if re.fullmatch(r"(?:skye|styrimp)\.env\.(?:new|settings-new)", path.name):
            yield path
        elif match := re.fullmatch(r"(?:\.compose|(?:skye|styrimp)\.env)\.([a-zA-Z0-9]{6})", path.name):
            # A date or a word is more likely a copy the administrator made.
            if not re.fullmatch(r"[0-9]+|[A-Z]?[a-z]+|[A-Z]+", match[1]):
                yield path
            else:
                print(f"Keep {path}. This configuration copy may contain secrets. Inspect it privately.")


def discard_journal():
    if JOURNAL.is_dir():
        staging = Path(tempfile.mkdtemp(dir=PRIVATE, prefix="install-"))
        JOURNAL.rename(staging)
        certificate.sync(PRIVATE)
        shutil.rmtree(staging)


def discard_private(records=False):
    if records or set(PRIVATE.iterdir()) == {PRIVATE / "lock"}:
        shutil.rmtree(PRIVATE)


def retained_message(version):
    args = ["--images", "FILE"] if (PRIVATE / "installed/images").exists() else []
    print(f"Live data and backups retained. Reinstall version {version} with {guest.command(ROOT, 'install', *args)}.")
    if args:
        print("Replace FILE with the matching image bundle path.")


def uninstall(delete):
    global STEP, PROJECT, ENV
    STEP = "uninstall"
    draft = Draft(ROOT)
    if (not any(path.exists() for path in (ENV, PRIVATE, CURRENT, DELETING))
            and not CURRENT.is_symlink() and not any((ROOT / "releases").glob("*"))):
        if draft.exists():
            print(f"No STYRIMP installation in {ROOT}. Only guided setup answers remain.")
            if input("Type uninstall to remove the answers [cancel]: ") == "uninstall":
                draft.discard()
                print("Removed saved setup answers.")
            else:
                print("Cancelled. Nothing removed.")
        else:
            print(f"No STYRIMP installation in {ROOT}. Nothing removed.")
        return
    if DELETING.exists() and not delete:
        raise Problem(f"Data deletion was interrupted. Run {UNINSTALL} --delete-data.")
    for entry in Path("/proc/self/mountinfo").read_text().splitlines():
        mount = entry.split()[4]
        if mount.startswith(str(ROOT) + "/"):
            raise Problem(f"Nested mount {mount} could contain other files. Verify it before retrying {UNINSTALL}.")
    if not delete and ENV.is_file() and not JOURNAL.is_dir() and not REMOVED.exists():
        version = config().get("STYRIMP_VERSION", "")
        installer = ROOT / "releases" / version / "deploy/installer.py"
        if not re.fullmatch(INSTALLED, version) or not installer.is_file():
            raise Problem(f"{installer} is missing. This release cannot reinstall retained data. "
                          f"For a running installation, update first with {UPDATE}. For a failed build use "
                          f"{UNINSTALL} --delete-data only after verifying backups. This erases live data.")
    if not ENV.exists() and not JOURNAL.is_dir():
        legacy_proof()
    PRIVATE.mkdir(mode=0o700, exist_ok=True)
    with locked(), contextlib.ExitStack() as stack:
        check_journals()
        pending = JOURNAL / ENV.name
        if pending.is_symlink():
            raise Problem(f"Unexpected link at {pending}. Check the saved configuration.")
        saved = ENV if ENV.exists() else pending
        installed = config(saved) if saved.exists() else {}
        if installed and (installed.get("STYRIMP_CERT_DIR") != str(ROOT / "certs")
                or not re.fullmatch(INSTALLED, installed.get("STYRIMP_VERSION", ""))):
            raise Problem(f"Verify STYRIMP_CERT_DIR and STYRIMP_VERSION in {saved} before removing {ROOT}.")
        saved_phase = (JOURNAL / "phase").read_text() if (JOURNAL / "phase").is_file() else ""
        started = saved_phase in ("start", "readiness", "systemd")
        retained = REMOVED.exists() or (JOURNAL / "retained").exists()
        early = not installed and not retained and not (PRIVATE / "installed").exists() and not started
        first_setup = not retained and saved_phase in ("configuration", "Docker packages")
        releases = legacy_proof() if not installed and not JOURNAL.exists() else release_dirs()
        marker = re.fullmatch(r"(?:deleting (skye|styrimp)( erased)?)?", DELETING.read_text() if DELETING.exists() else "")
        if not marker:
            raise Problem(f"Unexpected content in {DELETING}. Check {ROOT} before retrying {UNINSTALL}.")
        marked = marker[1]
        # From here on a volume with one of these names is somebody else's.
        erased = bool(marker[2])
        if early and not JOURNAL.exists() and not releases:
            # The last verified release was already moved into private staging.
            cleanup()
            # After an erased installation only its maintenance records were left.
            discard_private(erased)
            draft.discard()
            DELETING.unlink(missing_ok=True)
            print(f"No remaining release under {ROOT}. Volumes were not checked.")
            return
        if installed and REMOVED.exists() and not delete and not releases and not CURRENT.is_symlink():
            cleanup()
            discard_journal()
            draft.discard()
            retained_message(installed["STYRIMP_VERSION"])
            return
        docker = guest.local_engine() and guest.output("docker", "info") is not None
        if docker and not early and not installed:
            # An interrupted deletion recorded the project. Otherwise a container must prove it.
            project = marked or guest.orphaned_project(ROOT, PROJECT)
            if not project:
                raise Problem(f"The environment file in {ROOT} is missing and nothing shows which volumes belong to it. "
                              f"Restore it from {ROOT}/backups before retrying {UNINSTALL}.")
            PROJECT, ENV = project, ROOT / (project + ".env")
        elif marked not in (None, PROJECT):
            raise Problem(f"An interrupted deletion belongs to project {marked}, not {PROJECT}. Check {ROOT} before retrying {UNINSTALL}.")
        if docker and not erased and not guest.project_matches(ROOT, fresh=early, project=PROJECT):
            raise Problem(f"Cannot confirm {PROJECT} ownership for {ROOT}. Check docker compose ls and docker volume ls.")
        if not docker and not first_setup and (delete or not early):
            raise Problem(f"Docker is unavailable. Volumes were not checked for {ROOT}. Start the local Docker service and retry {UNINSTALL}.")
        if (ROOT / "update/work.lock").exists():
            work = stack.enter_context((ROOT / "update/work.lock").open("rb"))
            try:
                fcntl.flock(work, fcntl.LOCK_EX | fcntl.LOCK_NB)
            except BlockingIOError:
                raise Problem("Device work in progress. Wait for it to finish.")
        units = owned_units()
        if early and units:
            raise Problem(f"Verify ownership of {units[0]} and restore {ENV} before removing services.")
        if not installed and not early and not delete:
            raise Problem(f"Missing {ENV}. Restore it to keep live data or run {UNINSTALL} --delete-data.")
        # A complete journal proves that this installation created them. It never held live data.
        proven = early and saved_phase in PHASES and (JOURNAL / "exclude").is_file()
        unfinished = [path for path in (ENV, ROOT / "update") if path.exists()] if proven else []
        if (ROOT / "update") in unfinished and any(
                path.is_symlink() or not (path.name == "inbox" and path.is_dir() and not any(path.iterdir())
                                          or path.suffix == ".lock" and path.is_file()) for path in (ROOT / "update").iterdir()):
            print(f"Keep {ROOT}/update. It has files the installer did not create.")
            unfinished.remove(ROOT / "update")
        if early:
            print(f"Remove incomplete installation files under {ROOT}, including {CURRENT} and {ROOT}/certs.")
            for path in unfinished:
                print(path)
            for path in PRIVATE.iterdir():
                if path == JOURNAL or re.fullmatch(r"(install|release)-[a-z0-9_]{8}", path.name):
                    print(path)
        else:
            print(f"Remove {PROJECT} containers and network, current link and listed releases under", ROOT)
        for path in units + releases:
            print(path)
        print("Keep Docker and images. Backups stay in backups/ even after data deletion.")
        if early:
            print("No live data found. Keep backups." if docker else
                  "Docker is unavailable. Volumes were not checked and will stay untouched.")
        elif delete and not docker:
            print("Remove initial configuration only. Docker is unavailable. Volumes were not checked.")
        elif delete:
            print(f"Delete {ENV.name}, certs/, update/, .updater/ and these Docker volumes")
            print(*[PROJECT + "_" + name for name in guest.VOLUMES], sep="\n")
        else:
            print("Keep configuration, certificates, maintenance records and all volumes.")
        copies = list(temporary_configs()) if delete else []
        for path in copies:
            print("Remove temporary configuration", path)
        if input("Type uninstall to continue [cancel]: ") != "uninstall" or (
                delete and input("Type DELETE DATA to permanently erase live data: ") != "DELETE DATA"):
            print("Cancelled. Nothing removed.")
            return
        draft.discard()
        if delete and not erased:
            certificate.replace(DELETING, f"deleting {PROJECT}".encode())
        cleanup()
        for unit in units:
            run("systemctl", "disable", "--now", unit.name)
            unit.unlink()
        if units:
            run("systemctl", "daemon-reload")
        if not REMOVED.exists() and docker and not early and not erased:
            if installed and ENV.exists() and (CURRENT / "deploy/docker-compose.yml").is_file():
                run(*shell("compose down"))
            else:
                ids = guest.output("docker", "ps", "-aq", "--filter", f"label=com.docker.compose.project={PROJECT}")
                networks = guest.output("docker", "network", "ls", "--format", "{{.Name}}")
                if ids is None or networks is None or any(not re.fullmatch("[a-f0-9]{12,64}", i) for i in ids.split()):
                    raise Problem(f"Check docker compose ls before retrying {UNINSTALL}.")
                if ids:
                    run("docker", "rm", "-f", *ids.split())
                if f"{PROJECT}_default" in networks.splitlines():
                    run("docker", "network", "rm", f"{PROJECT}_default")
        if installed and not delete:
            # Preserve exclusions even when the original answers or key file
            # is still in the source directory on a later plain reinstall.
            for record in (JOURNAL / "exclude", PRIVATE / "installed/exclude"):
                if record.is_file():
                    certificate.replace(EXCLUDED, record.read_bytes())
                    break
            if pending.exists():
                publish()
            if (JOURNAL / "images").is_file():
                (PRIVATE / "installed").mkdir(exist_ok=True, mode=0o700)
                certificate.replace(PRIVATE / "installed/images", (JOURNAL / "images").read_bytes())
            certificate.replace(REMOVED, b"removed")
        if delete and not early and docker and not erased:
            names = guest.output("docker", "volume", "ls", "--format", "{{.Name}}")
            if names is None:
                raise Problem(f"Cannot list volumes. Check docker volume ls and retry {UNINSTALL} --delete-data.")
            for name in guest.VOLUMES:
                if PROJECT + "_" + name in names.splitlines():
                    run("docker", "volume", "rm", PROJECT + "_" + name)
            remaining = guest.output("docker", "volume", "ls", "--format", "{{.Name}}")
            if remaining is None or any(PROJECT + "_" + name in remaining.splitlines() for name in guest.VOLUMES):
                raise Problem(f"Cannot verify removal of all {PROJECT} volumes. Check docker volume ls and retry {UNINSTALL} --delete-data.")
            certificate.replace(DELETING, f"deleting {PROJECT} erased".encode())
        if delete and not early:
            # Keep the journal or verified release until the certificates are gone.
            if (ROOT / "certs").is_dir():
                shutil.rmtree(ROOT / "certs")
        for path in copies:
            path.unlink(missing_ok=True)
        if early:
            for name in ("tls.key.new", "tls.crt.new", "tls.crt", "tls.key"):
                (ROOT / "certs" / name).unlink(missing_ok=True)
            certs = ROOT / "certs"
            if certs.is_dir() and not any(certs.iterdir()):
                certs.rmdir()
        for path in unfinished:
            shutil.rmtree(path) if path.is_dir() else path.unlink()
        if not delete or early:
            discard_journal()
        DETAILS.unlink(missing_ok=True)
        CURRENT.unlink(missing_ok=True)
        for path in releases:
            trash = Path(tempfile.mkdtemp(dir=PRIVATE, prefix="release-"))
            path.rename(trash / "removed")
            certificate.sync(path.parent)
            shutil.rmtree(trash)
        if early:
            for path in (ROOT / "releases", ROOT / "backups"):
                if path.is_dir() and not any(path.iterdir()):
                    path.rmdir()
            discard_private()
        elif delete:
            if (ROOT / "update").is_dir():
                shutil.rmtree(ROOT / "update")
            ENV.unlink(missing_ok=True)
            certificate.sync(ROOT)
            discard_journal()
            shutil.rmtree(PRIVATE)
        DELETING.unlink(missing_ok=True)
        certificate.sync(ROOT)
        if not delete and installed:
            retained_message(installed["STYRIMP_VERSION"])
        else:
            if not docker:
                print("Initial setup files removed. Volumes were not checked. Backups retained.")
            else:
                print("Incomplete files removed." if early else "Live data erased. Backups retained.")
            print(f"For a fresh installation run {INSTALL} from an extracted release.")


def main():
    global STEP
    operation = sys.argv[1]
    parser = argparse.ArgumentParser(prog=f"deploy/{operation}.sh")
    if operation == "install":
        parser.add_argument("--check", action="store_true", help="read-only guest checks")
        parser.add_argument("--prepare", action="store_true", help="check the guest and print addresses and manifests for new apps")
        parser.add_argument("--advanced", action="store_true", help="include optional questions and allow custom ports")
        parser.add_argument("--config", type=Path, help="restricted KEY=value answers file")
        mode = parser.add_mutually_exclusive_group()
        mode.add_argument("--build", action="store_true", help="forget the saved bundle and build locally using internet access")
        mode.add_argument("--images", type=Path, help="offline image bundle in place of the local build")
        parser.add_argument("--non-interactive", action="store_true", help="accept supplied settings and defaults")
        parser.add_argument("--install-docker", action="store_true", help="install Docker if absent after consent")
    elif operation == "uninstall":
        parser.add_argument("--delete-data", action="store_true", help="also erase live data after typed confirmation")
    args = parser.parse_args(sys.argv[2:])
    if operation == "install" and args.prepare and (args.check or args.config or args.non_interactive):
        parser.error("Use --prepare without --check, --config or --non-interactive.")
    os.umask(0o077)
    if operation != "install" and guest.output("id", "-u") != "0":
        raise Problem(f"Run {guest.command(ROOT, operation)}.")
    safe_root()
    os.environ["STYRIMP_INSTALL_ROOT"] = str(ROOT)
    for name in (*q.FIELDS, "AUTH_SECRET", "POSTGRES_PASSWORD", "STYRIMP_CERT_DIR", "STYRIMP_TLS", "STYRIMP_IN_TRANSACTION",
                 "STYRIMP_CONSOLE_UPDATE", "COMPOSE_FILE", "COMPOSE_PROFILES"):
        os.environ.pop(name, None)
        os.environ.pop(name.replace("STYRIMP_", "SKYE_"), None)
    if operation == "install":
        install(args)
    elif operation == "uninstall":
        uninstall(args.delete_data)
    elif operation in ("status", "diagnostics"):
        STEP = operation
        status(operation == "diagnostics")


LAST_SIGNAL = signal.SIGINT


def interrupt(signum, _):
    global LAST_SIGNAL
    LAST_SIGNAL = signum
    raise KeyboardInterrupt


if __name__ == "__main__":
    signal.signal(signal.SIGTERM, interrupt)
    signal.signal(signal.SIGINT, interrupt)
    try:
        main()
    except q.ContinueLater:
        print("Setup paused. No installation changes made.")
        print("To continue, run", guest.command(ROOT, "install", *sys.argv[2:]))
    except (KeyboardInterrupt, EOFError, Problem, OSError, ValueError, KeyError, RuntimeError,
            subprocess.SubprocessError) as exc:
        interrupted = isinstance(exc, (KeyboardInterrupt, EOFError))
        if interrupted:
            reason = "Interrupted."
        elif isinstance(exc, OSError):
            reason = f"{exc.strerror or 'File operation failed'} at {exc.filename or ROOT}. Check access and disk space."
        elif isinstance(exc, Problem):
            reason = str(exc)
        else:
            reason = f"Cannot read the saved settings under {ROOT}. Check {ENV} or run {UNINSTALL}."
        print(f"{STEP} — {reason}", file=sys.stderr)
        if STEP == "build" and (JOURNAL / "images").is_file():
            print("Check the bundle and checksum, retry with --images FILE or use --build with internet access.", file=sys.stderr)
        elif STEP in PHASES:
            print(HINTS[PHASES.index(STEP)], file=sys.stderr)
        if STEP in PHASES and JOURNAL.is_dir():
            print(f"Saved configuration retained. To remove it run {UNINSTALL} --delete-data (erases live data).", file=sys.stderr)
            try:
                certificate.replace(JOURNAL / "failure", f"{STEP} — {reason}\n".encode())
                print("Redacted details in", JOURNAL / "failure", file=sys.stderr)
            except OSError:
                print("Cannot write the failure report. Redacted details above.", file=sys.stderr)
            print(f"Run {guest.command(ROOT, 'diagnostics')} for a redacted report.", file=sys.stderr)
        else:
            if STEP in ("preflight", "review"):
                print("No installation changes made.", file=sys.stderr)
        if isinstance(exc, q.ResumeCorrection):
            options = [arg for arg in sys.argv[2:] if arg != "--non-interactive"]
            print("Retry without --non-interactive:", guest.command(ROOT, "install", *options), file=sys.stderr)
        else:
            print("Retry", guest.command(ROOT, sys.argv[1], *sys.argv[2:]), file=sys.stderr)
        sys.exit(130 if interrupted else 1)
