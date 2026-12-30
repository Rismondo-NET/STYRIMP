"""Read-only checks on the application guest. No package or provider requests."""
import concurrent.futures
import ipaddress
import os
from pathlib import Path
import platform
import re
import shlex
import shutil
import socket
import ssl
import subprocess
import textwrap

from updater import env_file

BUILD = ("auth.docker.io", "registry-1.docker.io", "production.cloudflare.docker.com",
         "mcr.microsoft.com", "api.nuget.org", "registry.npmjs.org")
MICROSOFT = {"login.microsoftonline.com": "Entra sign-in and app tokens",
             "graph.microsoft.com": "Microsoft Graph directory access",
             "api.partnercenter.microsoft.com": "Partner Center customer and device access"}
VM = "Use a dedicated Linux VM from your hosting team."
UNITS = ("styrimp-updater.timer", "styrimp-settings.timer",
         "styrimp-updater.path", "styrimp-settings.path", "styrimp-certificate.path",
         "styrimp-updater.service", "styrimp-settings.service", "styrimp-certificate.service")
SYSTEM = Path("/etc/systemd/system")
VOLUMES = ("pgdata", "storage", "client_secrets", "access_record", "caddy_data", "caddy_config")


def command(root, operation, *args):
    prefix = ["sudo"]
    if str(root) != "/opt/styrimp":
        prefix.append(f"STYRIMP_INSTALL_ROOT={root}")
    return shlex.join([*prefix, str(Path(__file__).resolve().parent / (operation + ".sh")), *args])


def output(*args, timeout=12):
    try:
        return subprocess.run(args, stdin=subprocess.DEVNULL, capture_output=True, check=True,
                              text=True, timeout=timeout).stdout.strip()
    except (OSError, UnicodeError, subprocess.SubprocessError):
        return None


def endpoint(host):
    try:
        with socket.create_connection((host, 443), timeout=5) as conn:
            with ssl.create_default_context().wrap_socket(conn, server_hostname=host) as tls:
                tls.sendall(f"HEAD / HTTP/1.1\r\nHost: {host}\r\nConnection: close\r\n\r\n".encode())
                return tls.recv(16).startswith(b"HTTP/")
    except OSError:
        return False


def free(port):
    try:
        with socket.socket() as sock:
            sock.bind(("", port))
        return True
    except OSError:
        return False


def listener(port):
    details = output("ss", "-H", "-ltnp", "sport", "=", ":" + port) or ""
    names = sorted(set(re.findall(r'\("([\w.+-]+)",pid=', details)))
    return " Listening program: " + ", ".join(names) + "." if names else ""


HOSTS = Path("/etc/hosts")


def host_addresses(name):
    try:
        lines = HOSTS.read_text(errors="replace").splitlines()
    except OSError:
        return set()
    entries = [line.partition("#")[0].lower().split() for line in lines]
    return {entry[0] for entry in entries if name.lower() in entry[1:]}


def check_dns(name):
    interfaces = output("ip", "-o", "address", "show")
    local = set(re.findall(r"\binet6? ([^/ ]+)/", interfaces or "")) or set((output("hostname", "-I") or "").split())
    try:
        addresses = {item[4][0] for item in socket.getaddrinfo(name, None)}
    except (OSError, UnicodeError):
        addresses = set()
    try:
        local = {ip for ip in local if not ipaddress.ip_address(ip).is_loopback}
    except ValueError:
        local = set()
    remote = {ip for ip in addresses if not ipaddress.ip_address(ip).is_loopback}
    if addresses and addresses <= host_addresses(name):
        result = "resolves only through /etc/hosts on this guest. Verify DNS from a client"
    elif addresses and not remote:
        result = "resolves only to loopback on this guest. Check /etc/hosts and DNS"
    elif remote & local:
        return
    else:
        result = "resolves to " + ", ".join(sorted(remote)) if remote else "does not resolve"
    print(f"attention  {name} {result}. Guest addresses: {', '.join(sorted(local)) or 'unknown'}.")
    print("Check DNS and browser access. Different addresses can be normal behind a proxy or NAT.")


def supported():
    values = {}
    for line in Path("/etc/os-release").read_text().splitlines():
        key, _, value = line.partition("=")
        values[key] = value.strip('"')
    system, version = values.get("ID"), values.get("VERSION_ID", "")
    return ((system in ("rhel", "rocky", "almalinux") and version.split(".")[0] == "9")
            or (system == "debian" and version in ("12", "13"))
            or (system == "ubuntu" and version in ("22.04", "24.04", "26.04")))


def resources():
    cpu = len(os.sched_getaffinity(0))
    ram = int(Path("/proc/meminfo").read_text().split()[1]) // 1024
    limit = Path("/sys/fs/cgroup/memory.max")
    if limit.exists() and limit.read_text().strip().isdigit():
        ram = min(ram, int(limit.read_text()) >> 20)
    quota = Path("/sys/fs/cgroup/cpu.max")
    if quota.exists():
        count, period = quota.read_text().split()
        if count.isdigit():
            cpu = min(cpu, int(count) / int(period))
    return cpu, ram


def space(path):
    while not path.exists():
        path = path.parent
    return shutil.disk_usage(path).free >> 20


def containerd_root():
    # Docker 29 can keep layers on a separate filesystem from DockerRootDir.
    # Respect a running daemon's command-line override or alternate config.
    pid = output("systemctl", "show", "containerd.service", "--property=MainPID", "--value")
    args = []
    if pid and pid.isdecimal() and pid != "0":
        args = Path(f"/proc/{pid}/cmdline").read_bytes().decode().strip("\0").split("\0")
    config = []
    for i, arg in enumerate(args):
        key, sep, value = arg.partition("=")
        if key in ("--root", "--config", "-c"):
            value = value if sep else args[i + 1]
            if key == "--root":
                return value
            config = ["--config", value]
    dump = output("containerd", *config, "config", "dump")
    if dump is None:
        return None
    match = re.search(r"""^root\s*=\s*['"](/[^'"]+)['"]""", dump, re.M)
    return match[1] if match else None


def local_engine():
    if os.environ.get("DOCKER_HOST") or os.environ.get("DOCKER_CONTEXT"):
        return False
    return output("docker", "context", "show") == "default"


def own_release(root, config):
    """Whether a Compose file is one of this installation: a release, the current link or the update in progress."""
    path = Path(config.split(",")[0])
    if not path.is_absolute() or not path.resolve().is_relative_to(root):
        return False
    return path.resolve().relative_to(root).parts[0] in ("releases", "current", ".updater")


def orphaned_project(root, default):
    """The project of this installation when its environment file is gone. None if nothing proves it."""
    rows = output("docker", "ps", "-a", "--format",
                  '{{.Label "com.docker.compose.project"}}|{{.Label "com.docker.compose.project.config_files"}}')
    volumes = output("docker", "volume", "ls", "--format", "{{.Name}}")
    networks = output("docker", "network", "ls", "--format", "{{.Name}}")
    if rows is None or volumes is None or networks is None:
        return None
    projects = ("skye", "styrimp")
    containers = [row.partition("|")[::2] for row in rows.splitlines()]
    names = {project + "_" + name for project in projects for name in ("default", *VOLUMES)}
    if (not any(project in projects for project, _ in containers)
            and not names.intersection(volumes.splitlines() + networks.splitlines())):
        return default
    # A volume name or label says nothing about the folder. Only a container names its release.
    owners = {project for project, config in containers if project in projects and own_release(root, config)}
    return owners.pop() if len(owners) == 1 else None


def project_matches(root, fresh=False, project=None):
    # Project names are global to a daemon. Never adopt another project's data.
    project = project or env_file(root).stem
    paths = output("docker", "ps", "-a", "--filter", f"label=com.docker.compose.project={project}",
                   "--format", '{{.Label "com.docker.compose.project.config_files"}}|{{.Names}}')
    volumes = output("docker", "volume", "ls", "--format", "{{.Name}}")
    networks = output("docker", "network", "ls", "--format", "{{.Name}}")
    if paths is None or volumes is None or networks is None:
        return False
    if f"{project}_default" in networks.splitlines():
        if fresh or output("docker", "network", "inspect", "-f",
                           '{{index .Labels "com.docker.compose.project"}}', f"{project}_default") != project:
            return False
    named = set(volumes.splitlines())
    if fresh:
        # A missing configuration must never turn an old stack into a fresh install.
        return (not paths and not {"skye_default", "styrimp_default"}.intersection(networks.splitlines())
                and all(prefix + "_" + name not in named for prefix in ("skye", "styrimp") for name in VOLUMES))
    for row in paths.splitlines():
        if not own_release(root, row.partition("|")[0]):
            return False
    for name in VOLUMES:
        if project + "_" + name in named:
            labels = output("docker", "volume", "inspect", "-f",
                            '{{index .Labels "com.docker.compose.project"}}/{{index .Labels "com.docker.compose.volume"}}',
                            project + "_" + name)
            if labels != project + "/" + name:
                return False
    return True


def reachable(host):
    return endpoint(host) or endpoint(host)


def proxy_configured():
    return (any(os.getenv(k) for k in ("http_proxy", "HTTP_PROXY", "https_proxy", "HTTPS_PROXY",
                                       "ALL_PROXY", "all_proxy")) or
            output("docker", "info", "-f",
                   "{{if or .HTTPProxy .HTTPSProxy .RegistryConfig.Mirrors}}configured{{end}}") == "configured")


IMAGE_MIB = 6144
TEMP_MIB = 4096


def bundle_name(version, target):
    return f"styrimp-images-{version}-{target.split('/')[1]}.tar.gz"


def proven_release(path):
    compose = path / "deploy/docker-compose.yml"
    return (compose.resolve() == compose and compose.is_file()
            and re.search(rb"(?m)^[ \t]*image: (?:skye-api:|styrimp-api:|\$\{STYRIMP_VERSION:\+styrimp-api:\})", compose.read_bytes()))


def inspect_release(path):
    return f"Cannot identify STYRIMP in {path}. Inspect the folder and move it outside the installation before retrying."


def check(root, answers, install_docker, resume, check_only, unattended, built=False, bundle=None, version=None, prepare=False):
    blocked = []

    def report(ok, label, action, attention=False):
        if not ok and not attention:
            blocked.append(label)
        state = "passed" if ok else "attention" if attention else "blocked"
        print(textwrap.fill(f"{state:<10} {label}" + ("" if ok else ". " + action),
                            width=79, subsequent_indent="           "), flush=True)

    report(supported(), "Guest Linux release", "Use Rocky/Alma/RHEL 9, Debian 12/13 or Ubuntu 22.04/24.04/26.04.")
    report(platform.machine() in ("x86_64", "aarch64"), f"Architecture {platform.machine()}", "Use x86-64 or ARM64.")
    report(output("id", "-u") == "0", "Guest administrator", "Run with sudo.")
    cpu, ram = resources()
    report(cpu >= 2, f"{cpu:g} CPUs", "Use a guest with at least two CPUs.")
    report(ram >= 3700, f"{ram} MiB memory", "Verify that the guest has 4 GiB before kernel reservations.", ram >= 3328)
    report(output("systemctl", "show", "--property=Version") is not None, "systemd", "Service manager unavailable. " + VM)
    try:
        from zoneinfo import ZoneInfo
        ZoneInfo("Europe/Vienna")
        zone = True
    except (ImportError, KeyError):
        zone = False
    report(zone, "Python 3.9+ and Europe/Vienna", "Install guest time zone data.")
    report((output("openssl", "version") or "").startswith("OpenSSL 3."), "OpenSSL 3", "Install OpenSSL 3.")
    container = output("systemd-detect-virt", "--container")
    missing = not shutil.which("docker")
    adding = install_docker and missing and not container
    engine = not missing and local_engine() and output("docker", "info") is not None
    report(engine, "Local Docker Engine", "Will install after review." if adding else
           ("In a container guest, run sudo ./deploy/install-docker.sh first. "
            "It installs Docker Engine from download.docker.com and starts a test container." if container and missing else
            "Start the local default daemon. " + VM if container else
            "Use --install-docker if absent, or start the local default daemon. " + VM), adding)
    report(output("docker", "compose", "version") is not None, "Docker Compose plugin",
           "Will install after review." if adding else "Install the Docker Compose plugin.", adding)
    if container and not missing:
        report(False, "Container guest detected", "If local Docker cannot run here, ask your hosting team for a dedicated Linux VM.", engine)
    data = output("docker", "info", "-f", "{{.DockerRootDir}}") if engine else "/var/lib/docker"
    image_space = IMAGE_MIB if bundle else 4096
    disks = [("Docker", data, image_space), ("Installation", str(root), 1024)]
    if bundle:
        disks.append(("Temporary files", "/var/tmp", TEMP_MIB))
    driver = output("docker", "info", "-f", "{{json .DriverStatus}}") if engine else ""
    if driver is None:
        report(False, "Image store unknown", "Check docker info for the storage driver.", built)
    elif adding or "io.containerd.snapshotter.v1" in driver:
        store = "/var/lib/containerd" if adding else containerd_root()
        if store:
            disks.append(("containerd images", store, image_space))
        else:
            report(False, "Unknown containerd root", "Check containerd config dump on this guest.", built)
    for label, path, required in disks:
        mib = space(Path(path)) if path and path.startswith("/") else 0
        report(mib >= required, f"{label} disk at {path}, {mib} MiB free", f"Free at least {required} MiB.", built)
    existing = env_file(root).exists()
    if resume:
        report(False, "Saved installation", "Continue with the saved configuration.", True)
    else:
        leftovers = [root / p for p in ("current", "certs", "update", ".updater/installed")
                     if (root / p).exists() or (root / p).is_symlink()]
        certs = root / "certs"
        if certs.is_dir() and not any(certs.iterdir()):
            leftovers.remove(certs)
        releases = list((root / "releases").glob("*"))
        unknown = next((path for path in releases if not proven_release(path)), certs if leftovers == [certs] else None)
        leftovers.extend(releases)
        leftovers.extend(SYSTEM / unit for unit in UNITS if (SYSTEM / unit).exists() or (SYSTEM / unit).is_symlink())
        report(not leftovers, f"New installation at {root}",
               inspect_release(unknown) if unknown else
               f"Found {', '.join(map(str, leftovers))}. Run {command(root, 'uninstall')}.")
    if engine:
        report(project_matches(root, not existing and not resume), f"Docker project {env_file(root).stem}",
               f"Check docker compose ls and docker volume ls before using {root}.")
    for key, default in (("STYRIMP_HTTP_PORT", "80"), ("STYRIMP_HTTPS_PORT", "443")):
        port = answers.get(key) or default
        valid = re.fullmatch("[1-9][0-9]{0,4}", port) and int(port) <= 65535
        available = valid and free(int(port))
        owner = listener(port) if valid and not available else ""
        report(bool(available), f"{key} {port if valid else 'invalid'}",
               "Unavailable." + owner + (" Check before resuming." if resume else
                                        " Choose another port or free it and check again."),
               resume or not (check_only or unattended))
    hosts = (() if bundle else BUILD) + (("download.docker.com",) if adding else ())
    if bundle:
        arch = {"x86_64": "amd64", "aarch64": "arm64"}.get(platform.machine(), "unknown")
        expected = bundle_name(version, "linux/" + arch)
        hint = "Use --build to switch to a local build with internet access."
        report(bundle.is_file(), f"Image bundle {bundle}", "Copy the missing bundle here. " + hint, built)
        report(bundle.name == expected, "Bundle name", f"Use {expected}. " + hint, built)
        report(Path(str(bundle) + ".sha256").is_file(), "Bundle checksum",
               f"Copy {bundle}.sha256 beside the bundle. " + hint, built)
    if (check_only or resume) and answers.get("STYRIMP_HOSTNAME"):
        check_dns(answers["STYRIMP_HOSTNAME"])
    if check_only or prepare:
        hosts += tuple(MICROSOFT)
    if not hosts:
        return blocked, adding
    print("Checking outbound DNS and HTTPS...", flush=True)
    indirect = proxy_configured()
    with concurrent.futures.ThreadPoolExecutor(len(hosts)) as pool:
        for host, ok in zip(hosts, pool.map(reachable, hosts)):
            if host in MICROSOFT:
                report(ok, f"{host} for {MICROSOFT[host]}", "Check DNS, proxy and HTTPS access before use.", True)
                continue
            use = {"api.nuget.org": "NuGet packages", "registry.npmjs.org": "npm packages",
                   "mcr.microsoft.com": ".NET images", "download.docker.com": "Docker packages"}.get(host, "Docker images")
            report(ok, host, f"Two connections failed for {use}. Check DNS, proxy and HTTPS access.",
                   indirect or built)
    return blocked, adding
