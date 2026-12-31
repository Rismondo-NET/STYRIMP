"""Path selection for pull requests, the installer tests and the reviewed frontend diagnostic limits."""
from collections import Counter
from concurrent.futures import ThreadPoolExecutor, as_completed
from fnmatch import fnmatchcase
import json
import os
from pathlib import Path
import re
import shlex
import subprocess
import sys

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


def deploy_tests(folder=ROOT / "deploy/tests"):
    """Run every installer test file in its own process, at the same time. Each uses its own temporary folders."""
    scripts = sorted(folder.glob("*_test.py"))
    if not scripts:
        raise SystemExit("No installer tests found")
    failed = []
    with ThreadPoolExecutor(os.cpu_count()) as pool:
        running = {pool.submit(subprocess.run, [sys.executable, script], cwd=ROOT, stdin=subprocess.DEVNULL,
                               stdout=subprocess.PIPE, stderr=subprocess.STDOUT): script.name for script in scripts}
        for done in as_completed(running):
            result = done.result()
            print(f"== {running[done]} (exit {result.returncode})", flush=True)
            sys.stdout.buffer.write(result.stdout)
            sys.stdout.flush()
            if result.returncode:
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
