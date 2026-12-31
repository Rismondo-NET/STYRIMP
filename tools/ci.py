"""Path selection for pull requests, the installer tests and the reviewed frontend diagnostic limits."""
from collections import Counter
from concurrent.futures import ThreadPoolExecutor, as_completed
from fnmatch import fnmatchcase
import json
import os
from pathlib import Path
import re
import shlex
import signal
import subprocess
import sys
import tempfile
import time

ROOT = Path(__file__).resolve().parents[1]
WEB = ROOT / "platform-frontend"
BUILD = ("src/*", "global.json", "Platform.sln", "Directory.*", "*.props", "*.targets", "packages.lock.json",
         "NuGet.config", "nuget.config")
PATHS = {
    "backend": (*BUILD, "tests/*", "platform-frontend/public/third-party-licenses.txt"),
    "frontend": ("platform-frontend/*", "deploy/questions.py", "tools/console-reference.json", "VERSION", "LICENSE", "THIRD-PARTY-NOTICES.md"),
    "installer": ("deploy/*", "platform-frontend/lib/client-secrets/manifest-template.json", "VERSION"),
    # Both Docker build contexts, the bundle helper and imports, and smoke-test Compose mounts.
    "images": (*BUILD, "platform-frontend/*", "VERSION", ".dockerignore", "*.Dockerfile", "*.Dockerfile.dockerignore",
               "LICENSE", "THIRD-PARTY-NOTICES.md", ".gitattributes", "*/.gitattributes", "tools/release_check*",
               "tools/reviewed-binaries.sha256", "deploy/docker-compose.yml", "deploy/images.py", "deploy/images.lock",
               "deploy/guest.py", "deploy/updater.py", "deploy/tests/images_test.py", "deploy/Caddyfile", "deploy/caddy-tls.sh"),
}


NO_BUILD = ("docs/*.md", "docs/images/*", ".github/ISSUE_TEMPLATE/*", ".github/pull_request_template.md",
            "CONTRIBUTING.md", "SECURITY.md", "CHANGELOG.md", "docker-compose.yml",
            # The repository job runs the only tests that read it and docs/DESIGN.md.
            "README.md",
            # The repository job tests them, and only a release uses them.
            "tools/image_sources.py", "tools/image-sources.lock")


def selected(changed):
    # fnmatchcase treats / as an ordinary character, so src/* covers every subdirectory.
    jobs = set()
    for name in changed:
        matched = {job for job, paths in PATHS.items() if any(fnmatchcase(name, pattern) for pattern in paths)}
        if not matched and not any(fnmatchcase(name, pattern) for pattern in NO_BUILD):
            return set(PATHS)
        jobs.update(matched)
    return jobs


def summary(jobs):
    if set(jobs) != {"repository", *PATHS} or jobs["repository"]["result"] != "success":
        raise SystemExit("Required jobs missing or repository checks failed")
    selection = jobs["repository"]["outputs"]
    if set(selection) != set(PATHS):
        raise SystemExit("Incomplete job selection")
    for name in PATHS:
        expected = {"true": "success", "false": "skipped"}.get(selection[name])
        if not expected or jobs[name]["result"] != expected:
            raise SystemExit(f"{name} did not match the required result")


def check_copy(dockerfile):
    # Fail closed on new syntax. Stage-to-stage copies have no local source.
    for line in dockerfile.read_text().splitlines():
        if not re.match(r"^\s*(COPY|ADD)\s", line, re.I):
            continue
        parts = shlex.split(line)
        if parts[1].startswith("--from="):
            continue
        if len(parts) < 3 or any(not any(fnmatchcase(src, pattern) for pattern in PATHS["images"]) or ".." in Path(src).parts for src in parts[1:-1]):
            raise ValueError(f"{dockerfile.name}: review image paths for {line}")


def select():
    jobs = set(PATHS)
    if os.environ.get("GITHUB_EVENT_NAME") == "pull_request":
        changed = subprocess.check_output(["git", "diff", "--no-renames", "--name-only", "-z", "HEAD^1", "HEAD"], cwd=ROOT)
        jobs = selected(changed.decode().split("\0")[:-1])
    for job in PATHS:
        print(f"{job}={str(job in jobs).lower()}")


# A renamed or lost file fails here. A new file runs by itself and is added to this list.
INSTALLER_TESTS = ("certificate", "client-secrets", "compose-environment", "images", "installer", "restore", "settings", "updater")


def run_test(script, limit, deadline):
    """Exit code and output. A file keeps the output of a test that hangs, even if its children still hold it open."""
    if deadline <= time.monotonic():
        return f"not started within {limit} seconds", b""
    with tempfile.TemporaryFile() as output:
        test = subprocess.Popen([sys.executable, script], cwd=ROOT, stdin=subprocess.DEVNULL, stdout=output,
                                stderr=subprocess.STDOUT, start_new_session=True)
        try:
            code = test.wait(max(1, deadline - time.monotonic()))
        except subprocess.TimeoutExpired:
            os.killpg(test.pid, signal.SIGKILL)
            test.wait()
            code = f"no result within {limit} seconds"
        output.seek(0)
        return code, output.read()


def deploy_tests(folder=ROOT / "deploy/tests", expected=INSTALLER_TESTS, limit=720):
    """Run every installer test file in its own process, at the same time. Each uses its own temporary folders.
    One limit for all, waiting for a free processor included, stays below the 15 minutes of the job.
    A hanging file therefore still shows its output."""
    scripts = sorted(folder.glob("*_test.py"))
    if missing := {f"{name}_test.py" for name in expected} - {script.name for script in scripts}:
        raise SystemExit("Installer tests not found: " + ", ".join(sorted(missing)))
    print("Running " + ", ".join(script.name for script in scripts), flush=True)
    failed, deadline = [], time.monotonic() + limit
    with ThreadPoolExecutor(os.cpu_count()) as pool:
        running = {pool.submit(run_test, script, limit, deadline): script.name for script in scripts}
        for done in as_completed(running):
            code, output = done.result()
            print(f"== {running[done]} (exit {code})", flush=True)
            sys.stdout.buffer.write(output)
            sys.stdout.flush()
            if code != 0:
                failed.append(running[done])
    if failed:
        raise SystemExit("Installer tests failed: " + ", ".join(sorted(failed)))


def diagnostic_text(message):
    # Keep the statement and the marked source line. Line numbers would fail on every edit further up in the file.
    marked = re.search(r"^> *\d+ \|(.*)$", message, re.M)
    return message.split("\n", 1)[0] + (" | " + marked[1].strip() if marked else "")


def union_order(message):
    # TypeScript lists the members of a union in an order that changes between runs.
    return re.sub(r"'([^'{}]* \| [^'{}]*)'", lambda match: "'" + " | ".join(sorted(match[1].split(" | "))) + "'", message)


BASELINE = Counter({tuple(row[1:]): row[0] for row in json.loads((ROOT / "tools/ci-baseline.json").read_text())})


def check_baseline(counts):
    if counts != BASELINE:
        raise SystemExit(f"New diagnostics: {counts - BASELINE}\nRemove fixed entries: {BASELINE - counts}")


def diagnostics(lint, types):
    counts = Counter()
    files = json.loads(lint)
    if not isinstance(files, list) or not files:
        raise ValueError("ESLint did not report any files")
    for file in files:
        name = Path(file["filePath"]).relative_to(WEB).as_posix()
        for message in file["messages"]:
            text = diagnostic_text(message["message"])
            counts[name, message["severity"], message["ruleId"], text] += 1
            print(f'{name}:{message["line"]} {message["ruleId"]} {message["message"]}')
    for diagnostic in re.split(r"\n(?=\S)", types.strip()):
        if diagnostic:
            match = re.fullmatch(r"(.+?)\(\d+,\d+\): error (TS\d+): (.+)", diagnostic, re.S)
            if not match:
                raise ValueError(diagnostic)
            counts[match[1], 2, match[2], union_order(match[3])] += 1
    print(types)
    return counts


def frontend():
    lint = subprocess.run(["node_modules/.bin/eslint", ".", "--format", "json"], cwd=WEB, stdout=subprocess.PIPE, text=True)
    types = subprocess.run(["node_modules/.bin/tsc", "--noEmit", "--pretty", "false"], cwd=WEB, stdout=subprocess.PIPE, text=True)
    if lint.returncode not in (0, 1) or types.returncode not in (0, 1, 2):
        raise SystemExit("Frontend diagnostic tool failed")
    counts = diagnostics(lint.stdout, types.stdout)
    if (lint.returncode and not any(level == 2 and not str(rule).startswith("TS") for _, level, rule, _ in counts)
            or types.returncode and not types.stdout.strip()):
        raise SystemExit("Tool failed without diagnostics")
    check_baseline(counts)


if __name__ == "__main__":
    {"paths": select, "frontend": frontend, "deploy": deploy_tests, "summary": lambda: summary(json.loads(os.environ["RESULTS"]))}[sys.argv[1]]()
