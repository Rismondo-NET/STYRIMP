"""Replace guest-only probes in a private copy. Never contact external services."""
from pathlib import Path


def simulate(source, units):
    with (source / "deploy/setup_answers.py").open("a") as script:
        script.write(f"\nDIRECTORY = Path({str(units.parent / 'setup')!r})\nOWNER = os.geteuid()\n")
        script.write("""
def inspect_draft(event, args):
    if event == "os.rename" and Path(args[1]).parent == DIRECTORY:
        data = Path(args[0]).read_text()
        assert not any(value in data for value in ("fixture_hidden_value", "corrected_secret",
                                                    "test-password", "A" * 43 + "="))
        assert not q.SECRET.intersection(json.loads(data)["answers"])

import sys
sys.addaudithook(inspect_draft)
""")
    with (source / "deploy/guest.py").open("a") as script:
        script.write(f"\nSYSTEM = Path({str(units)!r})\n")
        script.write("""
def failed(label):
    return label in os.environ.get("BLOCK", "").split(",")

def supported():
    return not failed("os")

def resources():
    if failed("reserved"):
        return (2, 3500)
    return (1, 2000) if failed("resources") else (4, 8192)

def space(path):
    if failed("tempdisk") and str(path) == "/var/tmp":
        return 4095
    if failed("imagedisk") and str(path) == "/var/lib/docker":
        return 6143
    if failed("store") and str(path) == "/data/images":
        return 12
    return 256 if failed("disk") else 32000

def endpoint(host):
    if failed("retry"):
        attempts = getattr(endpoint, "attempts", {})
        endpoint.attempts = attempts
        attempts[host] = attempts.get(host, 0) + 1
        return attempts[host] == 2
    return not failed("network")

def free(port):
    if port == 8443 or failed("port" + str(port)):
        return False
    if port == 9443 and not hasattr(free, "retried"):
        free.retried = True
        return False
    return True

if failed("arch"):
    platform.machine = lambda: "unknown"
if failed("zone"):
    import zoneinfo
    zoneinfo.reset_tzpath([])
if failed("missing"):
    shutil.which = lambda _: None

HOSTS = SYSTEM / "hosts"

def resolve(name, port):
    if failed("no-dns"):
        raise socket.gaierror()
    address = "192.0.2.9" if failed("wrong-dns") else "192.0.2.1"
    addresses = ["127.0.1.1", "::1"] if failed("loopback") else [address]
    if failed("mixed"):
        addresses.append("127.0.0.1")
    return [(None, None, None, None, (ip, port)) for ip in addresses]

socket.getaddrinfo = resolve
""")
    with (source / "deploy/questions.py").open("a") as script:
        script.write("""
from urllib.parse import parse_qs

def check_arguments(event, args):
    if event == "socket.connect":
        raise AssertionError("Unexpected network access")
    if event == "open" and isinstance(args[0], (str, os.PathLike)) and (guest.failed("appeared") or guest.failed("vanished")):
        # Another run changes the state just before setup reads the version or opens the lock.
        path = Path(args[0])
        journal = Path(os.environ["STYRIMP_INSTALL_ROOT"], ".updater/install-journal")
        if guest.failed("appeared") and path.name == "VERSION":
            journal.mkdir(parents=True, exist_ok=True)
        if guest.failed("vanished") and path == journal.with_name("lock") and journal.exists():
            journal.rename(journal.with_name("elsewhere"))
    if event == "builtins.input":
        with open(os.getenv("PROMPTS", os.devnull), "a") as prompts:
            print(args[0], file=prompts)
    if event == "subprocess.Popen":
        assert "fixture_hidden_value" not in repr(args[1])
        assert "corrected_secret" not in repr(args[1])

sys.addaudithook(check_arguments)

class HTTPSConnection:
    def __init__(self, host, timeout):
        assert host == "login.microsoftonline.com"

    def request(self, method, path, body, headers):
        assert method == "POST" and path.endswith("/oauth2/v2.0/token")
        fields = parse_qs(body)
        assert fields["grant_type"] == ["client_credentials"]
        assert fields["client_secret"][0] not in Path("/proc/self/cmdline").read_bytes().decode()
        scope = fields["scope"][0]
        with open(os.getenv("CALLS", os.devnull), "a") as calls:
            print("token", path, scope, file=calls)
        partner = "partnercenter" in scope
        if guest.failed("competing") and partner:
            # An administrator starts another setup and a removal while this one waits.
            for command in (["install.sh", "--non-interactive"], ["uninstall.sh", "--delete-data"]):
                other = subprocess.run(["bash", str(Path(__file__).with_name(command[0])), *command[1:]],
                                       env=dict(os.environ, BLOCK=""), input="uninstall\\nDELETE DATA\\n", text=True,
                                       stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
                print("competing", other.returncode, other.stdout)
        if guest.failed("deleting") and partner:
            # Another run installs and then fails to delete everything.
            root = Path(os.environ["STYRIMP_INSTALL_ROOT"])
            root.mkdir(exist_ok=True)
            (root / ".deleting").write_text("deleting styrimp")
        if guest.failed("corrected") and partner:
            # An administrator corrects the saved client ID by hand while setup waits.
            saved = Path(os.environ["STYRIMP_INSTALL_ROOT"], "styrimp.env")
            saved.write_text(saved.read_text().replace("30000000-0000-0000-0000-000000000009", "30000000-0000-0000-0000-000000000008"))
        if guest.failed("unreachable"):
            raise TimeoutError("fixture_hidden_value")
        if guest.failed("offline-first") and guest.failed("partner") == partner:
            marker = Path(os.environ["CALLS"] + ".offline")
            if not marker.exists():
                marker.touch()
                raise TimeoutError("fixture_hidden_value")
        self.code = next((int(item) for item in os.getenv("BLOCK", "").split(",") if item.isdigit()), 0)
        if guest.failed("partner") != ("partnercenter" in scope) or fields["client_secret"] == ["corrected_secret"]:
            self.code = 0
        if guest.failed("swapped"):
            expected = "10000000-0000-0000-0000-000000000003" if partner else "10000000-0000-0000-0000-000000000002"
            self.code = 0 if fields["client_id"] == [expected] else 7000215
        if guest.failed("review-client") and fields["client_id"] == ["30000000-0000-0000-0000-000000000002"]:
            self.code = 700016
        if self.code == 700016 and fields["client_id"] == ["20000000-0000-0000-0000-000000000002"]:
            self.code = 0
        if self.code and guest.failed("once"):
            marker = Path(os.environ["CALLS"] + ".refused")
            if marker.exists():
                self.code = 0
            marker.touch()
        if path.startswith("/20000000-0000-0000-0000-000000000001/"):
            self.code = 0

    def getresponse(self):
        self.status = 400 if self.code else 200
        return self

    def read(self, size):
        if guest.failed("malformed"):
            return b"fixture_hidden_value"
        return json.dumps({"error_codes": [self.code], "error_description": "fixture_hidden_value"}
                          if self.code else {"access_token": "fixture_hidden_value"}).encode()

    def close(self):
        pass
""")
