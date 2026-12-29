"""Replace guest-only probes in a private copy. Never contact external services."""
from pathlib import Path


def simulate(source, units):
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
    if port == 8443:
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
""")
