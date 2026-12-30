"""One child at a time. Kill before each mutation and command, then retry and preflight."""
import contextlib
import io
import os
from pathlib import Path
import shutil
import signal
import sys
import tempfile
import traceback
from unittest.mock import patch

DEPLOY = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(DEPLOY))


def seed(root, scenario):
    version = (DEPLOY.parent / "VERSION").read_text().strip()
    release = root / "releases" / version
    private = root / ".updater"
    (root / "certs").mkdir(parents=True)
    (root / "certs/tls.key").write_text("fixture")
    (root / "backups").mkdir()
    if scenario != "first":
        (release / "deploy").mkdir(parents=True)
        (release / "deploy/docker-compose.yml").write_text("  image: styrimp-api:fixture")
        (root / "current").symlink_to(release)
    if scenario == "legacy":
        return
    record = private / ("installed" if scenario == "normal" else "install-journal")
    record.mkdir(parents=True)
    phase = {"normal": "systemd", "first": "Docker packages", "build": "build", "empty": "build"}[scenario]
    (record / "phase").write_text(phase)
    (record / "exclude").write_text("[]")
    (root / "styrimp.env").write_text(
        f"STYRIMP_VERSION='{version}'\nSTYRIMP_CERT_DIR='{root}/certs'\nSTYRIMP_PUBLIC_URL='https://example.test'\n"
        "BACKGROUND_JOBS_ENABLED='true'\nDEVICES_PROVIDER_WRITES_ENABLED='false'\n")
    if scenario == "empty":
        (root / "styrimp.env").write_text("")
        (root / "update").mkdir()
        (root / "update/work.lock").touch()
    if scenario == "normal":
        (private / "backup-record").touch()
        (release / "deploy/installer.py").touch()
        (root / "update").mkdir()
        (root / "update/work.lock").touch()
        (private / "units-installed").touch()
        (private / "styrimp-settings.path").write_text(f"{root}/update")
        shutil.copy(private / "styrimp-settings.path", guest.SYSTEM)


def output(*args):
    return {("id", "-u"): "0", ("openssl", "version"): "OpenSSL 3.0",
            ("docker", "info", "-f", "{{.DockerRootDir}}"): "/var/lib/docker"}.get(args, "")


def remove(delete):
    with patch("builtins.input", side_effect=["uninstall", "DELETE DATA"]):
        installer.safe_root()
        installer.uninstall(delete)


def interrupt_at(index, delete):
    count = 0

    def audit(event, args):
        nonlocal count
        if event in ("os.remove", "os.rename", "os.rmdir", "os.mkdir", "os.chmod", "fixture.command") or (
                event == "open" and args[2] & (os.O_WRONLY | os.O_RDWR | os.O_CREAT)):
            count += 1
            if count == index:
                os.kill(os.getpid(), signal.SIGKILL)

    pid = os.fork()
    if not pid:
        try:
            sys.addaudithook(audit)
            remove(delete)
        except BaseException:
            traceback.print_exc()
            os._exit(1)
        os._exit(0)
    status = os.waitstatus_to_exitcode(os.waitpid(pid, 0)[1])
    if status not in (0, -signal.SIGKILL):
        raise AssertionError(f"Child failed at point {index}")
    return status == 0


def sweep(root, scenario, delete):
    for index in range(1, 200):
        if root.exists():
            shutil.rmtree(root)
        seed(root, scenario)
        with contextlib.redirect_stdout(io.StringIO()) as transcript:
            guest.local_engine = lambda: scenario != "first"
            try:
                if interrupt_at(index, delete):
                    return index - 1
                remove(delete)
                assert not installer.JOURNAL.exists() and not installer.DELETING.exists()
                assert not installer.CURRENT.is_symlink() and not installer.release_dirs()
                assert installer.ENV.exists() == (not delete and scenario not in ("legacy", "empty"))
                assert not delete or not installer.PRIVATE.exists(), "maintenance records remain"
                assert scenario != "empty" or not (root / "update").exists()
                # The prerequisite is supplied again before checking a fresh installation.
                guest.local_engine = lambda: True
                installer.main()
            except BaseException:
                print(scenario, delete, index, transcript.getvalue(), file=sys.stderr)
                raise
    raise AssertionError("Sweep did not finish")


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as directory:
        root = Path(directory) / "guest"
        os.environ["STYRIMP_INSTALL_ROOT"] = str(root)
        import installer
        import guest
        import setup_answers

        setup_answers.DIRECTORY = Path(directory) / "setup"

        guest.SYSTEM = Path(directory) / "units"
        guest.SYSTEM.mkdir()
        guest.output = output
        guest.resources = lambda: (4, 8192)
        guest.supported = lambda: True
        guest.space = lambda _: 32000
        # No worker threads before fork. Connectivity has separate tests.
        guest.BUILD = ()
        guest.MICROSOFT = {}
        guest.free = guest.shutil.which = lambda _: True
        installer.run = lambda *args: sys.audit("fixture.command", *args)
        sys.argv = ["installer.py", "install", "--check"]
        for scenario in ("legacy", "normal", "first", "build", "empty"):
            for delete in (False, True):
                print(scenario, "delete" if delete else "plain", sweep(root, scenario, delete), flush=True)
