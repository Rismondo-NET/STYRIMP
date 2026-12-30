#!/usr/bin/env python3
"""Checks that a revision is consistent and fit to publish. Standard library and Git only.

  release_check.py                          versions, changelog and the published tree of HEAD
  release_check.py --tag v1.2.3             also: the tag matches, is newer than every stable tag and has a dated changelog
  release_check.py --package DIR            also: write the archive and its checksum, then open it as the updater does
  release_check.py --public --patterns FILE also: license, secret scan and private identifiers (one regex per line)
  release_check.py --snapshot DIR --patterns FILE  run public checks and save the checked revision in an empty directory
  release_check.py --tree DIR --public --patterns FILE  recheck an unpacked snapshot without Git
  release_check.py --build-context DIR  export the checked image inputs without private publication checks
  release_check.py --notes                  print the changelog section of VERSION

.gitattributes decides what is published: files marked export-ignore stay in the source repository.
Findings name the place only, never the text."""
import argparse, hashlib, html, importlib.util, json, os, re, shutil, subprocess, sys, tarfile, tempfile
from datetime import datetime
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
STABLE = r"(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)"
LICENSES = "platform-frontend/public/third-party-licenses.txt"
BINARY_LIST = "tools/reviewed-binaries.sha256"
SIGNATURES = {".png": b"\x89PNG\r\n\x1a\n", ".jpg": b"\xff\xd8\xff", ".jpeg": b"\xff\xd8\xff", ".woff2": b"wOF2",
              ".xlsx": b"PK\x03\x04"}
# Decoding alone does not prove that a file is text. A new type needs an entry here or a reviewed hash.
TEXT_TYPES = set(".cs .csproj .css .csv .dockerignore .example .gitattributes .gitignore .gitkeep .html .js .json .lock .md .mjs .mts"
                 " .path .props .py .service .sh .sha256 .sln .sql .svg .targets .timer .ts .tsx .txt .yml .yaml .dockerfile".split())
TEXT_NAMES = {"LICENSE", "VERSION", "Caddyfile"}
# A drawing can carry a picture or a page. Entities, escapes and declarations could hide one, so they are refused as well.
EMBEDDED = re.compile(r"data:|<!|\\|<(?:[\w.-]+:)?(?:image|feimage|foreignobject|script|style)\b")
INTERNAL = re.compile(r"t3-thread[:]//|thread[:]delegated-task:|mcp[:]launch:|^# (?:Agent Instructions|Session handoff)", re.I)
REQUIRED = (BINARY_LIST, LICENSES, "README.md", "CHANGELOG.md", "CONTRIBUTING.md", "SECURITY.md", "THIRD-PARTY-NOTICES.md", "VERSION",
            "docs/INSTALL.md", "docs/GETTING-STARTED.md", "deploy/install.sh", "tests/Platform.Tests/Platform.Tests.csproj")
SAMPLE_MAIL = re.compile(r"(^|[@.])(example|test|invalid|localhost)$|(^|[@.])example\.(com|net|org)$|^objects\.githubusercontent\.com$")
PRIVATE_IP = (r"(10\.\d+\.\d+\.\d+|192\.168\.\d+\.\d+|172\.(1[6-9]|2\d|3[01])\.\d+\.\d+"
              r"|100\.(6[4-9]|[7-9]\d|1[01]\d|12[0-7])\.\d+\.\d+)")
PRIVATE_NET = re.compile(r"(?<![\d.])" + PRIVATE_IP + r"(?!\.?\d)")
PRIVATE_FILENAME = re.compile(r"(?<!\d)" + PRIVATE_IP + r"(?!\d)")
MAIL = re.compile(r"[\w.%+-]+@((?:[a-zA-Z0-9-]+\.)+[a-zA-Z]{2,})")
UNWANTED = re.compile(r"(^|/)(AGENTS\.md|CLAUDE\.md|\.mcp\.json|\.git|\.env|\.env\.(?!example$).*|node_modules|bin|obj|\.next|out|core\.\d+)(/|$)"
                      r"|\.(pem|key|pfx|p12|dmp|log|har|sqlite|bak|dump|env)$", re.I)


def git(*args, cwd=ROOT):
    return subprocess.run(["git", *args], cwd=cwd, check=True, capture_output=True, text=True).stdout


def number(version):
    return tuple(int(part) for part in version.split("."))


def changelog(tree, version):
    """The text under '## 1.2.3 ...', without its heading."""
    text = (tree / "CHANGELOG.md").read_text(encoding="utf-8")
    found = re.search(rf"^## {re.escape(version)}(?: [^\n]*)?\n(.*?)(?=^## |\Z)", text, re.M | re.S)
    return found.group(1).strip() if found else ""


def is_date(text):
    try:
        return datetime.strptime(text, "%d.%m.%Y").strftime("%d.%m.%Y") == text
    except ValueError:
        return False


def check_versions(tree, tag=None, tags=()):
    version = (tree / "VERSION").read_text().strip()
    if not re.fullmatch(STABLE, version):
        return ["VERSION must be MAJOR.MINOR.PATCH"]
    found = []
    package = json.loads((tree / "platform-frontend/package.json").read_text())
    lock = json.loads((tree / "platform-frontend/package-lock.json").read_text())
    for name, value in (("package.json", package["version"]), ("package-lock.json", lock["version"]),
                        ("package-lock.json packages", lock["packages"][""]["version"])):
        if value != version:
            found.append(f"platform-frontend/{name}: version differs from VERSION")
    notices = (tree / "THIRD-PARTY-NOTICES.md").read_text(encoding="utf-8")
    used = set(package.get("dependencies", {}))
    for project in (tree / "src").rglob("*.csproj"):
        used.update(re.findall(r'PackageReference Include="([^"]+)"', project.read_text(encoding="utf-8-sig")))
    found += [f"THIRD-PARTY-NOTICES.md: {name} is missing" for name in sorted(used) if f"| {name} |" not in notices]
    first = re.search(r"^## ([^\n]*)", (tree / "CHANGELOG.md").read_text(encoding="utf-8"), re.M)
    first = first.group(1).split(" · ") if first else [""]
    if not changelog(tree, version):
        found.append("CHANGELOG.md: no notes for VERSION")
    elif first[0] != version:
        found.append("CHANGELOG.md: the first section is not VERSION")
    elif tag is not None and not (len(first) == 2 and is_date(first[1])):
        found.append("CHANGELOG.md: the release has no date")
    released = [t[1:] for t in tags if re.fullmatch("v" + STABLE, t)]
    others = [v for v in released if v != version]
    if others and number(version) < max(map(number, others)):
        found.append("VERSION: older than a released version")
    if tag is not None and tag != "v" + version:
        found.append("The tag does not match VERSION")
    return found


def headings(text):
    names, seen = set(), {}
    for line in re.sub(r"^```.*?^```", "", text, flags=re.M | re.S).splitlines():
        if match := re.match(r"#{1,6} +(.+?) *#*$", line):
            plain = re.sub(r"\[([^]]*)\]\([^)]*\)", r"\1", match.group(1)).lower()
            slug = re.sub(r"[^\w\- ]", "", plain).replace(" ", "-")
            count = seen.get(slug, 0)
            seen[slug] = count + 1
            names.add(f"{slug}-{count}" if count else slug)
    return names


def check_links(tree):
    found = []
    for page in sorted(tree.rglob("*.md")):
        text = re.sub(r"^\s*```.*?^\s*```", lambda m: "\n" * m.group().count("\n"), page.read_text(encoding="utf-8"), flags=re.M | re.S)
        for match in re.finditer(r"\]\(([^)\s]+)\)|(?:src|srcset|href)=\"([^\"]+)\"", text):
            link = match.group(1) or match.group(2)
            if re.match(r"[a-z]+:", link):
                continue
            path, _, anchor = link.partition("#")
            target = (page.parent / path).resolve() if path else page.resolve()
            where = f"{page.relative_to(tree)}:{text.count(chr(10), 0, match.start()) + 1}"
            if not target.is_relative_to(tree.resolve()) or not target.exists():
                found.append(f"{where}: link to a missing file")
            elif anchor and target.suffix == ".md" and anchor not in headings(target.read_text(encoding="utf-8")):
                found.append(f"{where}: link to a missing heading")
    return found


def private_mail(text):
    return any(not SAMPLE_MAIL.search(m.group(1).lower()) for m in MAIL.finditer(text))


def check_tree(tree, withheld=(), patterns=()):
    found = [f"{name}: missing from the published files" for name in REQUIRED if not (tree / name).is_file()]
    reviewed = {}
    if (tree / BINARY_LIST).is_file():
        for line in (tree / BINARY_LIST).read_text().splitlines():
            digest, _, name = line.partition("  ")
            if not name or not re.fullmatch("[0-9a-f]{64}", digest) or name in reviewed:
                found.append(f"{BINARY_LIST}: invalid or duplicate entry")
            else:
                reviewed[name] = digest
    for path in sorted(tree.rglob("*")):
        name = path.relative_to(tree).as_posix()
        # Dots can delimit both extensions and addresses in a file name.
        if (PRIVATE_FILENAME.search(name) or private_mail(name)
                or INTERNAL.search(name) or any(p.search(name) for p in patterns)):
            found.append("Private identifier in a file name")
            continue
        if not path.is_file():
            continue
        data = path.read_bytes()
        if UNWANTED.search(name):
            found.append(f"{name}: generated or private file")
        if len(data) > 2 << 20:
            found.append(f"{name}: larger than 2 MiB")
        signature = SIGNATURES.get(path.suffix.lower())
        if signature or name in reviewed:
            if any(mark in data for mark in (b"Exif\0", b"EXIF", b"XMP ", b"eXIf", b"tEXt", b"iTXt", b"zTXt", b"http://ns.adobe.com/xap")):
                found.append(f"{name}: image with metadata")
            elif not signature or not data.startswith(signature):
                found.append(f"{name}: invalid binary signature")
            elif reviewed.get(name) != hashlib.sha256(data).hexdigest():
                found.append(f"{name}: new or changed binary needs review")
            continue
        try:
            text = data.decode("utf-8")
        except UnicodeDecodeError:
            found.append(f"{name}: unreviewed binary file")
            continue
        kind = path.suffix.lower() or (path.name if path.name.startswith(".") else "")
        if "\0" in text or (kind not in TEXT_TYPES and path.name not in TEXT_NAMES and not UNWANTED.search(name)) or (kind == ".svg" and embeds(text)):
            found.append(f"{name}: unreviewed binary file")
        for row, line in enumerate(text.splitlines(), 1):
            where = f"{name}:{row}"
            if PRIVATE_NET.search(line) and not (name == "Platform.sln" and line.startswith("MinimumVisualStudioVersion = ")):
                found.append(f"{where}: private network address")
            # License texts name their authors and how to reach them. Private identifiers are still found there.
            if path.name != "package-lock.json" and name != LICENSES and private_mail(line):
                found.append(f"{where}: mail address outside the example domains")
            if any(item in line for item in withheld) and name not in (".gitattributes", ".gitignore", ".dockerignore"):
                found.append(f"{where}: names a file that is not published")
            if INTERNAL.search(line):
                found.append(f"{where}: internal note")
            if any(p.search(line) for p in patterns):
                found.append(f"{where}: private identifier")
    return found + check_links(tree)


def embeds(drawing):
    text = html.unescape(drawing).lower()
    return bool(EMBEDDED.search(text)) or "data:" in re.sub(r"\s+", "", text)


def export(target, revision):
    """Extract exactly what a release archive of this revision contains."""
    with tempfile.TemporaryFile() as stream:
        subprocess.run(["git", "archive", "--format=tar", revision], cwd=ROOT, check=True, stdout=stream)
        stream.seek(0)
        with tarfile.open(fileobj=stream) as archive:
            if any(not (entry.isfile() or entry.isdir()) for entry in archive):
                raise ValueError("Only regular files and directories may be published")
            archive.extractall(target, filter="data")
    kept = {p.relative_to(target).as_posix() for p in target.rglob("*") if p.is_file()}
    return sorted(set(git("-c", "core.quotepath=off", "ls-tree", "-r", "--name-only", revision).splitlines()) - kept)


def check_context(tree, revision):
    # Check directories too. An ignored parent hides every child from git archive.
    names = [p.relative_to(tree).as_posix() for p in tree.rglob("*")]
    attrs = subprocess.run(["git", "check-attr", "--source=" + revision, "-z", "--stdin", "export-ignore"],
                           cwd=ROOT, input="\0".join(names) + "\0", check=True, capture_output=True, text=True)
    if any(value == "set" for value in attrs.stdout.split("\0")[2::3]):
        return ["Image context includes a withheld path"]
    return []


def package(directory, revision, version):
    directory.mkdir(parents=True, exist_ok=True)
    sys.dont_write_bytecode = True
    sys.path.insert(0, str(ROOT / "tools"))
    from publish import source_name
    name = source_name(version)
    archive = directory / name
    subprocess.run(["git", "archive", "--format=tar.gz", f"--prefix=styrimp-{version}/", "-o", str(archive), revision], cwd=ROOT, check=True)
    digest = hashlib.sha256(archive.read_bytes()).hexdigest()
    (directory / (name + ".sha256")).write_text(f"{digest}  {name}\n")
    # The installed updater refuses anything unusual, so open the archive with its own rules.
    spec = importlib.util.spec_from_file_location("updater", ROOT / "deploy/updater.py")
    updater = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(updater)
    with tempfile.TemporaryDirectory() as work:
        updater.unpack(archive, Path(work) / "tree", version)
    print(f"{name} {digest}")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--revision", default="HEAD")
    parser.add_argument("--tag")
    parser.add_argument("--package", type=Path)
    parser.add_argument("--public", action="store_true")
    output = parser.add_mutually_exclusive_group()
    output.add_argument("--snapshot", type=Path)
    output.add_argument("--build-context", type=Path)
    parser.add_argument("--tree", type=Path)
    parser.add_argument("--patterns", type=Path)
    parser.add_argument("--notes", action="store_true")
    args = parser.parse_args()
    target = args.snapshot or args.build_context
    if args.tree and (not args.public or target or args.package or args.notes or args.tag or args.revision != "HEAD"):
        parser.error("--tree is only for rechecking an unpacked snapshot with --public")
    if args.tree and (args.tree.is_symlink() or not args.tree.is_dir() or (args.tree / ".git").exists() or
                      any(p.is_symlink() or not (p.is_dir() or p.is_file()) for p in args.tree.rglob("*"))):
        parser.error("--tree needs an unpacked directory with regular files only and no Git history")
    if target:
        if args.notes or args.package:
            parser.error("Directory export cannot be combined with --notes or --package")
        if target.is_symlink() or (target.exists() and
                (not target.is_dir() or any(target.iterdir()))):
            parser.error("Directory export needs an empty or new directory")
        args.public = args.public or bool(args.snapshot)
    if args.public and args.notes:
        parser.error("--notes cannot run public checks")
    if args.notes:
        print(changelog(ROOT, (ROOT / "VERSION").read_text().strip()))
        return 0
    if args.public and not args.patterns:
        parser.error("--public needs --patterns")
    try:
        patterns = [re.compile(line) for line in args.patterns.read_text().splitlines() if line.strip()] if args.patterns else []
    except re.error:
        parser.error("Invalid expression in the private patterns file")
    if args.public and not patterns:
        parser.error("The private patterns file is empty")
    revision = None if args.tree else git("rev-parse", "--verify", "--end-of-options", args.revision + "^{commit}").strip()
    # Scan the exact directory we hand over. A failed check leaves no partial snapshot.
    with tempfile.TemporaryDirectory(dir=target.parent if target else None) as work:
        tree = args.tree or Path(work) / "tree"
        withheld = [] if args.tree else export(tree, revision)
        found = check_versions(tree, args.tag, [] if args.tree else git("tag", "--list").split())
        found += check_tree(tree, withheld, patterns)
        if args.build_context:
            found += check_context(tree, revision)
        if args.public:
            if not (tree / "LICENSE").is_file():
                found.append("LICENSE: missing")
            scanner = shutil.which("gitleaks")
            if not scanner:
                found.append("gitleaks: not installed, secrets were not scanned")
            elif subprocess.run([scanner, "detect", "--no-git", "--no-banner", "--redact", "-s", str(tree)], capture_output=True).returncode:
                found.append("gitleaks: findings in the published files. Run it with --redact to see the places")
        version = (tree / "VERSION").read_text().strip()
        count = sum(p.is_file() for p in tree.rglob("*"))
        if target and not found:
            tree.rename(target)
    for line in found:
        print(line)
    if found:
        print(f"{len(found)} findings", file=sys.stderr)
        return 1
    print(f"STYRIMP {version}: {count} files, {len(withheld)} withheld, no findings")
    if args.package:
        package(args.package, revision, version)
    return 0


if __name__ == "__main__":
    sys.exit(main())
