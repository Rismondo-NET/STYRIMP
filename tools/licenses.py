#!/usr/bin/env python3
"""Collect the license texts of every library in the web and API images.

Writes platform-frontend/public/third-party-licenses.txt. Run it after a dependency was added or
updated, with `npm ci` and `dotnet build Platform.sln` done before. The frontend and backend tests fail
when a library is missing from the file.
"""
import json
import os
from pathlib import Path
import re
import sys

REPO = Path(__file__).resolve().parents[1]
WEB = REPO / "platform-frontend"
TARGET = WEB / "public/third-party-licenses.txt"
NUGET = Path(os.environ.get("NUGET_PACKAGES", Path.home() / ".nuget/packages"))
TEXTS = REPO / "tools/license-texts"
PINS = json.loads((REPO / "tools/image-sources.lock").read_text())
FILE = re.compile(r"(licen[cs]e|copying|notices?|third-?party-?notices?)([._-].*)?$", re.I)
LINE = "=" * 100

# Libraries that Next.js carries without a license file or a license field.
BUNDLED = {"babel-packages": "MIT", "constants-browserify": "MIT"}


def read(path):
    text = path.read_text(encoding="utf-8-sig", errors="replace").replace("\r\n", "\n")
    return "\n".join(line.rstrip() for line in text.expandtabs(4).splitlines()).strip("\n")


def files(folder):
    found = sorted(path for path in folder.iterdir() if path.is_file() and FILE.fullmatch(path.name))
    # The commercial terms of Hangfire do not apply. STYRIMP uses it under the LGPL.
    return [path for path in found if path.name not in ("LICENSE_ROYALTYFREE", "LICENSE_STANDARD") and path.suffix != ".rtf"]


def standard(license, holder):
    """The published text of a license, for packages that only name it."""
    chosen = {"MS-PL OR Apache-2.0": "Apache-2.0"}.get(license, license)
    path = TEXTS / f"{chosen}.txt"
    if not path.is_file():
        raise SystemExit(f"No text for license {license!r}. Add {path.relative_to(REPO)}.")
    return f"{holder}\n\n{read(path)}".strip()


def npm():
    lock = json.loads((WEB / "package-lock.json").read_text())["packages"]
    for key, entry in lock.items():
        if not key or entry.get("dev"):
            continue
        name = key.rpartition("node_modules/")[2]
        if name.startswith("@next/swc-"):
            continue  # The compiler. It stays in the build stage.
        folder = WEB / key
        if entry.get("optional") or entry.get("devOptional"):
            continue  # Native image libraries. next.config leaves them out of the server.
        texts = [read(path) for path in files(folder)]
        if not texts:
            author = json.loads((folder / "package.json").read_text()).get("author", "")
            author = author.get("name", "") if isinstance(author, dict) else author
            texts = [standard(entry.get("license"), f"Copyright (c) {author or 'the ' + name + ' authors'}")]
        yield name, entry.get("license"), texts


def next_bundled():
    root = WEB / "node_modules/next/dist/compiled"
    for manifest in sorted(root.rglob("package.json")):
        folder = manifest.parent
        data = json.loads(manifest.read_text())
        name = str(folder.relative_to(root))
        texts = [read(path) for path in files(folder)]
        license = data.get("license") or BUNDLED.get(name)
        if not texts and not license:
            print(f"Part of Next.js without terms of its own: {name}", file=sys.stderr)
            continue
        if not texts:
            author = data.get("author", "")
            author = author.get("name", "") if isinstance(author, dict) else author
            texts = [standard(license, f"Copyright (c) {author or 'the ' + name + ' authors'}")]
        yield f"{name} (in next)", license or "see text", texts
    # Bundled without a manifest.
    if (root / "@modelcontextprotocol/sdk").is_dir():
        yield "@modelcontextprotocol/sdk (in next)", "MIT", [standard("MIT", "Copyright (c) 2024 Anthropic, PBC")]


def nuget():
    assets = json.loads((REPO / "src/Platform.API/obj/project.assets.json").read_text())
    for key, entry in next(iter(assets["targets"].values())).items():
        shipped = [path for kind in ("runtime", "runtimeTargets", "native", "resource") for path in entry.get(kind, {})
                   if not path.endswith("_._")]
        if entry["type"] != "package" or not shipped:
            continue
        name, _, version = key.partition("/")
        folder = NUGET / name.lower() / version.lower()
        spec = read(next(folder.glob("*.nuspec")))
        license = re.search(r'<license type="expression">([^<]+)', spec)
        license = license[1] if license else None
        holder = re.search(r"<copyright>([^<]*)", spec)
        authors = re.search(r"<authors>([^<]*)", spec)
        holder = holder[1].strip() if holder else "Copyright (c) " + authors[1].strip()
        texts = [read(path) for path in files(folder)]
        own = [path for path in files(folder) if not re.search("notice", path.name, re.I)]
        if not own:
            texts.insert(0, standard(license, holder))
        if name == "Hangfire.PostgreSql":
            texts.append(read(TEXTS / "LGPL-3.0.txt"))
        if name.startswith("Hangfire"):
            project = "Hangfire.PostgreSql" if name == "Hangfire.PostgreSql" else "Hangfire"
            if project + "@" + version not in PINS:
                raise SystemExit(f"Pin sources for {name} {version} before regenerating notices")
            # Only the packages of Hangfire itself also allow later versions.
            license = "LGPL-3.0" if name == "Hangfire.PostgreSql" else "LGPL-3.0-or-later"
        yield name, license or "see text", texts


def hangfire_sources():
    lines = ["The Hangfire libraries are unmodified, separate DLL files in the API image, so you can replace them.",
             "The matching sources are available at:"]
    for key, pin in PINS.items():
        name, version = key.split("@", 1)
        if not name.startswith("Hangfire"):
            continue
        packages = [name] if name != "Hangfire" else ["Hangfire.Core", "Hangfire.AspNetCore", "Hangfire.NetCore"]
        for package in packages:
            spec = read(next((NUGET / package.lower() / version).glob("*.nuspec")))
            if f'commit="{pin["revision"]}"' not in spec:
                raise SystemExit(f"Check the source commit for {package} {version}")
        lines.append(f"{name} {version}  https://github.com/{pin['repository']}/tree/{pin['revision']}")
    return lines


def main():
    sections = [("Web server and pages", list(npm())), ("Libraries inside Next.js", list(next_bundled())),
                ("API", list(nuget()))]
    groups = {}
    for _, packages in sections:
        for name, _, texts in packages:
            for text in texts:
                groups.setdefault(text, []).append(name)
    numbers = {text: number for number, text in enumerate(groups, 1)}
    out = ["Third-party licenses", "",
           "STYRIMP includes or is built with the libraries below. Each keeps its own license. The numbers after a",
           "library are the texts that apply to it. Where a package names its license without including the text,",
           "the published text of that license is printed with the copyright line of the package.", "",
           *hangfire_sources()]
    for title, packages in sections:
        out += ["", LINE, title, LINE, ""]
        for name, license, texts in sorted(set((n, l, tuple(t)) for n, l, t in packages), key=lambda row: row[0].lower()):
            out.append(f"{name} | {license} | {', '.join(str(numbers[text]) for text in dict.fromkeys(texts))}")
    for text, number in numbers.items():
        out += ["", LINE, f"Text {number}", LINE, "", text]
    TARGET.write_text("\n".join(out) + "\n", encoding="utf-8")
    print(f"{TARGET.relative_to(REPO)}: {sum(len(p) for _, p in sections)} libraries, {len(groups)} texts, {TARGET.stat().st_size // 1024} KB")


if __name__ == "__main__":
    main()
