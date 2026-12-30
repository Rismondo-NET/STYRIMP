"""Publish only the checked assets of this tag. Never replace a conflicting release."""
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import time


PREPARATION = "v0.4.19"
CUTOVER = "v0.4.20"


def include_images(event):
    # Public redistribution awaits review of corresponding source and operating-system notices.
    return event["repository"]["private"] is True


def number(tag):
    return tuple(map(int, tag[1:].split(".")))


def source_name(version):
    # Older console helpers select the highest .tar.gz pair across release pages.
    # Leave 0.4.19 as their last match, even after later versions are published.
    suffix = "tgz" if number("v" + version) >= number(CUTOVER) else "tar.gz"
    return f"styrimp-{version}.{suffix}"


def gh(*args):
    return subprocess.check_output(["gh", *args], text=True)


def pair(directory, filename):
    archive = directory / filename
    checksum = directory / (filename + ".sha256")
    if not archive.is_file() or not checksum.is_file() or archive.stat().st_size >= 2 << 30:
        raise SystemExit(f"Missing or oversized asset for {filename}")
    with archive.open("rb") as stream:
        digest = hashlib.file_digest(stream, "sha256").hexdigest()
    if checksum.read_text() != f"{digest}  {filename}\n":
        raise SystemExit(f"Checksum mismatch for {filename}")
    return {archive: "sha256:" + digest, checksum: "sha256:" + hashlib.sha256(checksum.read_bytes()).hexdigest()}


def assets(directory, *names):
    files = {}
    for filename in names:
        files.update(pair(directory, filename))
    if set(directory.iterdir()) != set(files):
        raise SystemExit(f"Unexpected files in {directory}")
    return files


def verify_tag(tag, commit, required):
    refs = json.loads(gh("api", f"repos/{{owner}}/{{repo}}/git/matching-refs/tags/{tag}"))
    ref = next((r["object"] for r in refs if r["ref"] == "refs/tags/" + tag), None)
    if ref is None and not required:
        return
    while ref and ref["type"] == "tag":
        ref = json.loads(gh("api", "repos/{owner}/{repo}/git/tags/" + ref["sha"]))["object"]
    if not ref or ref["type"] != "commit" or ref["sha"] != commit:
        raise SystemExit(f"{tag} is missing or points to a different commit")


def inspect(expected, commit):
    # List includes drafts. A failed API call must never be treated as an absent release.
    pages = json.loads(gh("api", "--paginate", "--slurp", "repos/{owner}/{repo}/releases?per_page=100"))
    found, stable = {}, {}
    for page in pages:
        for release in page:
            tag = release["tag_name"]
            if not release["draft"] and not release["prerelease"] and re.fullmatch(r"v\d+\.\d+\.\d+", tag):
                stable[tag] = release
            if tag not in expected:
                continue
            files = {path.name: digest for path, digest in expected[tag].items()}
            uploaded = {item["name"]: item.get("digest") for item in release["assets"] if item["state"] == "uploaded"}
            # The stable tag already exists and is checked below. Only a companion draft creates its tag from this target.
            if (tag in found or (tag.startswith("images-") and release["target_commitish"] != commit) or release["prerelease"] != tag.startswith("images-")
                    or len(release["assets"]) != len(files) or uploaded != files):
                raise SystemExit(f"{tag} conflicts with the expected commit, release type, files or checksums")
            found[tag] = release
    own = next(tag for tag in expected if not tag.startswith("images-"))
    # A faster cutover build must never publish before the preparation release.
    # Check again for later tags on repositories serving pre-cutover installations.
    if own == CUTOVER or (number(own) > number(CUTOVER) and any(number(t) < number(CUTOVER) for t in stable)):
        name = source_name(PREPARATION[1:])
        files = stable.get(PREPARATION, {}).get("assets", [])
        if len(files) != 2 or {a["name"] for a in files if a["state"] == "uploaded"} != {name, name + ".sha256"}:
            raise SystemExit(f"Publish {PREPARATION} with its archive and checksum first")
    # A late repeat of an old draft must not become the latest release.
    if own not in stable and any(number(tag) > number(own) for tag in stable):
        raise SystemExit(f"A newer version than {own} is already released")
    for tag in expected:
        verify_tag(tag, commit, not tag.startswith("images-") or (tag in found and not found[tag]["draft"]))
    return found


def settled(expected, commit, ready):
    # GitHub can list a new or changed release a little later. Only reading is repeated, never a write.
    for wait in (2, 4, 8, 16, 30, 0):
        found = inspect(expected, commit)
        if found.keys() == expected.keys() and ready(found):
            break
        time.sleep(wait)
    return found


def publish(tag, commit, images, root=Path(".")):
    if not re.fullmatch(r"v\d+\.\d+\.\d+", tag) or not re.fullmatch("[0-9a-f]{40}", commit):
        raise SystemExit("Expected a stable tag and commit SHA")
    version = tag[1:]
    expected = {tag: assets(root / "dist", source_name(version))}
    if images:
        expected["images-" + tag] = assets(root / "images", f"styrimp-images-{version}-amd64.tar.gz",
                                           f"styrimp-sources-{version}-amd64.tar")

    for name, files in expected.items():
        # The state can change between two writes, so read it again before each one.
        if name in inspect(expected, commit):
            continue
        options = (["--verify-tag", "--notes-file", str(root / "notes.md")] if name == tag else
                   ["--prerelease", "--notes", "Optional Linux amd64 bundle. See docs/INSTALL.md."])
        gh("release", "create", name, *map(str, files), "--draft", "--target", commit,
           "--title", "STYRIMP " + name, *options)

    # Re-read both drafts before either publication and check the companion before exposing stable.
    for name in reversed(expected):
        found = settled(expected, commit, lambda found: name != tag or not images or not found["images-" + tag]["draft"])
        if found.keys() != expected.keys():
            raise SystemExit("A required release is missing")
        if name == tag and images and found["images-" + tag]["draft"]:
            raise SystemExit("The image release is still a draft")
        if found[name]["draft"]:
            gh("api", "repos/{owner}/{repo}/releases/" + str(found[name]["id"]), "--method", "PATCH",
               "-F", "draft=false", "-f", "make_latest=" + ("true" if name == tag else "false"))
    found = settled(expected, commit, lambda found: not found[tag]["draft"])
    if tag not in found or found[tag]["draft"]:
        raise SystemExit("The stable release is still a draft")


if __name__ == "__main__":
    images = include_images(json.loads(Path(os.environ["GITHUB_EVENT_PATH"]).read_text()))
    if sys.argv[1:] == ["policy"]:
        print("images=" + str(images).lower())
    elif sys.argv[1:] == ["publish"]:
        images = images and os.environ.get("IMAGE_COMPANION") == "true"
        sha = os.environ["GITHUB_SHA"]
        gh("run", "download", os.environ["GITHUB_RUN_ID"], "--name", "source-" + sha)
        if images:
            gh("run", "download", os.environ["GITHUB_RUN_ID"], "--name", "images-" + sha, "--dir", "images")
        publish(os.environ["GITHUB_REF_NAME"], sha, images)
    else:
        raise SystemExit("Expected policy or publish")
