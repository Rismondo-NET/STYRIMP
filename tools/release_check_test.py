#!/usr/bin/env python3
"""Tests for release_check.py with small synthetic trees."""
import hashlib, io, json, os, re, shutil, subprocess, sys, tarfile, tempfile, unittest
from contextlib import redirect_stdout, redirect_stderr
from unittest.mock import patch
from pathlib import Path
import xml.etree.ElementTree as ET
sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).parent))
import release_check as r
import backend_tests
import ci
import publish
import image_sources as sources


class ReleaseCheck(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.tree = Path(self.temp.name)
        for name in r.REQUIRED:
            self.write(name, "text\n")
        self.write(r.BINARY_LIST, "")
        self.version("1.2.3")
        self.write("CHANGELOG.md", "# Changelog\n\n## 1.2.3 · 01.02.2027\n\n- New.\n\n## 1.2.2\n\n- Old.\n")

    def write(self, name, text):
        path = self.tree / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(text if isinstance(text, bytes) else text.encode())

    def version(self, value, package=None):
        self.write("VERSION", value + "\n")
        self.write("platform-frontend/package.json", json.dumps({"version": package or value}))
        self.write("platform-frontend/package-lock.json", json.dumps({"version": package or value, "packages": {"": {"version": package or value}}}))

    def test_consistent_tree_passes(self):
        self.assertEqual([], r.check_versions(self.tree, "v1.2.3", ["v1.2.2", "images-v9.0.0", "v2.0.0-rc.1"]) + r.check_tree(self.tree))
        self.assertEqual("- New.", r.changelog(self.tree, "1.2.3"))

    def test_packaged_archive_and_checksum_match_the_publisher(self):
        for version, suffix in (("0.4.19", "tar.gz"), ("0.4.20", "tar.gz"), ("0.4.21", "tgz")):
            with self.subTest(version=version):
                directory = self.tree / version
                name = f"styrimp-{version}.{suffix}"

                def archive(command, **kwargs):
                    self.assertIn("--format=tar.gz", command)
                    self.assertIn(f"--prefix=styrimp-{version}/", command)
                    with tarfile.open(command[command.index("-o") + 1], "w:gz") as package:
                        data = version.encode()
                        member = tarfile.TarInfo(f"styrimp-{version}/VERSION")
                        member.size = len(data)
                        package.addfile(member, io.BytesIO(data))
                        for path in (r.ROOT / "deploy").iterdir():
                            if path.is_file():
                                package.add(path, arcname=f"styrimp-{version}/deploy/{path.name}")

                with patch.object(subprocess, "run", archive), redirect_stdout(io.StringIO()):
                    r.package(directory, "fixture", version)
                self.assertEqual(set(publish.assets(directory, name)), {directory / name, directory / (name + ".sha256")})

    def test_version_drift(self):
        self.assertEqual(1, len(r.check_versions(self.tree, "v1.2.4")))
        self.assertEqual(1, len(r.check_versions(self.tree, None, ["v1.10.0"])))
        self.version("1.2.3", "0.0.1")
        self.assertEqual(3, len(r.check_versions(self.tree)))
        self.version("1.2.30")
        self.assertEqual(["CHANGELOG.md: no notes for VERSION"], r.check_versions(self.tree))
        self.write("CHANGELOG.md", "## 1.2.31 · 02.02.2027\n\n- Newer.\n\n## 1.2.30 · not released yet\n\n- New.\n")
        self.assertEqual(["CHANGELOG.md: the first section is not VERSION"], r.check_versions(self.tree))
        self.write("CHANGELOG.md", "## 1.2.30 · not released yet\n\n- New.\n")
        self.assertEqual([], r.check_versions(self.tree))
        self.assertEqual(["CHANGELOG.md: the release has no date"], r.check_versions(self.tree, "v1.2.30"))
        for bad, good in (("99.99.0000", False), ("1.1.2027", False), ("not released yet · 01.01.2027", False), ("01.01.2027", True)):
            self.write("CHANGELOG.md", f"## 1.2.30 · {bad}\n\n- New.\n")
            self.assertEqual(good, not r.check_versions(self.tree, "v1.2.30"), bad)
        for bad in ("1.2", "01.2.3", "1.2.3-rc.1", "v1.2.3"):
            self.version(bad)
            self.assertTrue(r.check_versions(self.tree))

    def test_every_dependency_has_a_notice(self):
        self.write("src/A/A.csproj", '<PackageReference Include="Some.Library" Version="1" />')
        self.assertEqual(["THIRD-PARTY-NOTICES.md: Some.Library is missing"], r.check_versions(self.tree))
        self.write("THIRD-PARTY-NOTICES.md", "| Some.Library | MIT |\n")
        self.assertEqual([], r.check_versions(self.tree))

    def test_findings_name_the_place_and_not_the_text(self):
        for name, text, reason in (
                ("a.md", "ok\nhost 192.168" + ".7.9\n", "a.md:2: private network"), ("b.cs", "x@real-company" + ".com", "b.cs:1: mail"),
                ("c.md", "see docs/PLAN.md", "c.md:1: names a file"), ("d.txt", "Internal Name", "d.txt:1: private identifier"),
                ("j.txt", "Internal host 192.168" + ".7.9.", "j.txt:1: private network"), ("install/styrimp.env", "A=1", "install/styrimp.env: generated or private"),
                ("one.ppm", b"P6 1 1 255\nABC", "one.ppm: unreviewed binary"), ("noext", "text", "noext: unreviewed binary"),
                ("i.svg", "<image href='data:image/png;base64,AAAA'/>", "i.svg: unreviewed binary"),
                ("e.png", b"\x89PNG tEXt", "e.png: image with metadata"), (".env", "A=1", ".env: generated or private"),
                ("f.md", "[x](gone.md)", "f.md:1: link to a missing file"), ("g.md", "[x](#gone)", "g.md:1: link to a missing heading"),
                ("h.md", '<img src="../../etc/passwd">', "h.md:1: link to a missing file")):
            with self.subTest(name):
                self.write(name, text)
                found = r.check_tree(self.tree, ["docs/PLAN.md"], [re.compile("internal name", re.I)])
                self.assertEqual(1, len(found), found)
                self.assertTrue(found[0].startswith(reason), found)
                self.assertNotIn("real-company", found[0])
                (self.tree / name).unlink()

    def test_drawings_cannot_hide_embedded_content(self):
        picture = "<rect fill='url(%s)'/>"
        for text in ("<a href='data:image/png;BASE64,AAAA'/>", "<a href='data:image/png;base64&#44;AAAA'/>", "<a href='da&#x74;a&colon;image/png,A'/>",
                     "<a href='da\nta:image/png,A'/>", picture % "\\64 ata:x", "<!DOCTYPE svg [<!ENTITY a 'b'>]><svg/>",
                     "<svg:image href='https://example.com/a.png'/>", "<feImage/>", "<foreignObject/>", "<script/>", "<STYLE/>"):
            with self.subTest(text):
                self.write("i.svg", text)
                self.assertEqual(["i.svg: unreviewed binary file"], r.check_tree(self.tree, [], []))
        self.write("i.svg", "<svg><title>Styles, scripts and images</title><path d='M0 0h1'/></svg>")
        self.assertEqual([], r.check_tree(self.tree, [], []))

    def test_private_names_and_unreviewed_binaries(self):
        for name in ("log-192.168" + ".7.9.txt", "a@real-company" + ".com.txt", "thread:" + "delegated-task:notes"):
            self.write(name, "ok")
        self.write("new.jpg", b"\xff\xd8\xffprivate marker")
        self.write("bad.woff2", b"broken")
        self.write("new.xlsx", r.SIGNATURES[".xlsx"])
        self.write("changed.png", r.SIGNATURES[".png"] + b"changed")
        self.write(r.BINARY_LIST, hashlib.sha256(b"broken").hexdigest() + "  bad.woff2\n" + "0" * 64 + "  changed.png\n")
        findings = r.check_tree(self.tree)
        self.assertEqual(findings.count("Private identifier in a file name"), 3)
        self.assertIn("bad.woff2: invalid binary signature", findings)
        self.assertIn("new.xlsx: new or changed binary needs review", findings)
        for name in ("changed.png", "new.jpg"):
            self.assertIn(f"{name}: new or changed binary needs review", findings)

    def test_tree_rejects_root_link_and_special_entries(self):
        link = self.tree / "link"
        link.symlink_to(self.tree)
        for path in (link, self.tree):
            if path == self.tree:
                link.unlink()
                os.mkfifo(self.tree / "pipe")
            with patch.object(sys, "argv", ["check", "--public", "--tree", str(path), "--patterns", str(self.tree / "VERSION")]), \
                    redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
                r.main()

    def test_context_rejects_ignored_ancestor(self):
        self.write("hidden/data", "text")
        result = subprocess.CompletedProcess([], 0, "hidden\0export-ignore\0set\0")
        with patch.object(subprocess, "run", return_value=result) as git:
            self.assertTrue(r.check_context(self.tree, "HEAD"))
            self.assertIn("hidden", git.call_args.kwargs["input"].split("\0"))

    def test_snapshot_only_hands_over_a_checked_tree(self):
        self.write("LICENSE", "terms")
        with tempfile.TemporaryDirectory() as work:
            target = Path(work) / "snapshot"
            target.mkdir()
            patterns = Path(work) / "patterns"
            patterns.write_text("withheld fixture")

            def extract(tree, revision):
                shutil.copytree(self.tree, tree)
                return []

            with patch.object(r, "git", return_value=""), patch.object(r, "export", extract), \
                    patch.object(r.shutil, "which", return_value="true"), \
                    patch.object(sys, "argv", ["check", "--patterns", str(patterns), "--snapshot", str(target)]), \
                    redirect_stdout(io.StringIO()), redirect_stderr(io.StringIO()):
                self.write("README.md", "withheld fixture")
                self.assertEqual(1, r.main())
                self.assertFalse(list(target.iterdir()))
                self.write("README.md", "public")
                with patch.object(subprocess, "run", return_value=subprocess.CompletedProcess([], -9)):
                    self.assertEqual(1, r.main())
                    self.assertFalse(list(target.iterdir()))
                self.assertEqual(0, r.main())
                with self.assertRaises(SystemExit):
                    r.main()
                self.assertEqual("public", (target / "README.md").read_text())

    def test_pr_paths(self):
        for name in ("deploy/install.sh", "deploy/tests/updater_test.py", "deploy/update-trial.yml"):
            self.assertEqual({"installer"}, ci.selected([name]))
        self.assertNotIn("images", ci.selected(["docker-compose.yml"]))
        for name in ("src/Core/a.cs", "platform-frontend/app/page.tsx", "platform-frontend/package-lock.json",
                     "deploy/web.Dockerfile", "deploy/new.Dockerfile", "deploy/images.lock", "deploy/guest.py"):
            self.assertIn("images", ci.selected([name]), name)
        # --no-renames reports the deleted path even when moved outside the build context.
        self.assertIn("images", ci.selected(["deploy/images.lock", "docs/archive"]))
        for name in (".github/workflows/release.yml", "tools/ci.py"):
            self.assertEqual(set(ci.PATHS), ci.selected([name]))

        for name in ("LICENSE", "THIRD-PARTY-NOTICES.md"):
            self.assertEqual({"frontend", "images"}, ci.selected([name]))
        self.assertEqual(set(ci.PATHS), ci.selected(["docs/INSTALL.md", "unknown/input"]))
        self.assertEqual(set(), ci.selected(["docs/INSTALL.md", ".github/ISSUE_TEMPLATE/bug.yml"]))
        self.assertEqual(set(), ci.selected(["tools/image_sources.py", "tools/image-sources.lock"]))
        # The repository job runs the tests that read these two, so they need no build.
        self.assertEqual(set(), ci.selected(["README.md", "docs/DESIGN.md"]))
        workflow = (r.ROOT / ".github/workflows/repository.yml").read_text()
        for test in ("repository-names.test.mjs", "design-tokens.test.mjs"):
            self.assertIn("platform-frontend/scripts/" + test, workflow)
        for name in (".gitattributes", "nested/.gitattributes", "tools/release_check.py"):
            self.assertIn("images", ci.selected([name]))

    def test_installer_tests_all_run_and_any_failure_fails(self):
        self.assertIn("python3 tools/ci.py deploy\n", (r.ROOT / ".github/workflows/deploy.yml").read_text())
        with tempfile.TemporaryDirectory() as folder:
            tests = Path(folder)
            with self.assertRaises(SystemExit) as missing:
                ci.deploy_tests(tests, ("a", "b"))
            self.assertEqual("Installer tests not found: a_test.py, b_test.py", str(missing.exception))
            (tests / "a_test.py").write_text("print('ran a')")
            (tests / "b_test.py").write_text("raise SystemExit(1)")
            (tests / "c_test.py").write_text("print('ran c')")
            (tests / "fixture.py").write_text("raise SystemExit(1)")
            output = io.TextIOWrapper(io.BytesIO(), encoding="utf-8")
            with redirect_stdout(output), self.assertRaises(SystemExit) as failure:
                ci.deploy_tests(tests, ("a", "b"))
            self.assertEqual("Installer tests failed: b_test.py", str(failure.exception))
            text = output.buffer.getvalue().decode()
            for expected in ("ran a", "ran c", "== b_test.py (exit 1)"):
                self.assertIn(expected, text)
            # The child process keeps the output open after its parent is gone.
            (tests / "b_test.py").write_text("import subprocess, time\nprint('started b', flush=True)\n"
                                             "subprocess.Popen(['sleep', '30'])\ntime.sleep(30)")
            output = io.TextIOWrapper(io.BytesIO(), encoding="utf-8")
            with redirect_stdout(output), self.assertRaises(SystemExit):
                ci.deploy_tests(tests, ("a", "b"), 2)
            self.assertIn("== b_test.py (exit no result within 2 seconds)\nstarted b", output.buffer.getvalue().decode())
            # With one processor c still waits when the time is over. It must not start late and pass.
            output = io.TextIOWrapper(io.BytesIO(), encoding="utf-8")
            with redirect_stdout(output), patch.object(ci.os, "cpu_count", return_value=1), self.assertRaises(SystemExit) as late:
                ci.deploy_tests(tests, ("a", "b"), 2)
            self.assertEqual("Installer tests failed: b_test.py, c_test.py", str(late.exception))
            self.assertIn("== c_test.py (exit not started within 2 seconds)", output.buffer.getvalue().decode())
            (tests / "b_test.py").write_text("")
            with redirect_stdout(io.TextIOWrapper(io.BytesIO(), encoding="utf-8")):
                ci.deploy_tests(tests, ("a", "b"))

    def test_the_named_installer_tests_are_the_ones_in_the_folder(self):
        self.assertEqual({p.name for p in (r.ROOT / "deploy/tests").glob("*_test.py")},
                         {f"{name}_test.py" for name in ci.INSTALLER_TESTS})

    def test_summary_requires_jobs_selections_and_results(self):
        choices = {name: "true" for name in ci.PATHS}
        jobs = {name: {"result": "success"} for name in ci.PATHS}
        jobs["repository"] = {"result": "success", "outputs": choices}
        ci.summary(jobs)
        for name in ci.PATHS:
            with self.assertRaises(SystemExit):
                ci.summary({k: v for k, v in jobs.items() if k != name})
            del choices[name]
            with self.assertRaises(SystemExit):
                ci.summary(jobs)
            choices[name] = "unknown"
            with self.assertRaises(SystemExit):
                ci.summary(jobs)
            choices[name] = "true"
            for value in ("skipped", "failure", "cancelled"):
                with self.assertRaises(SystemExit):
                    ci.summary({**jobs, name: {"result": value}})
            choices[name] = "false"
            jobs[name]["result"] = "skipped"
            ci.summary(jobs)

    def test_workflow_dependencies(self):
        folder = r.ROOT / ".github/workflows"
        release = (folder / "release.yml").read_text()
        for job, workflow in (("backend", "backend"), ("frontend", "frontend"), ("installer", "deploy"), ("images", "images")):
            self.assertIn(f"  {job}:\n    needs: prepare\n    uses: ./.github/workflows/{workflow}.yml\n", release)
        self.assertIn("  publish:\n    needs: [prepare, backend, frontend, installer, images]\n", release)
        # The group must not contain the tag, or two releases could publish at the same time.
        self.assertIn("    concurrency:\n      group: publish-release\n      queue: max\n", release.split("\n  publish:\n")[1])
        self.assertIn("needs: [repository, backend, frontend, installer, images]", (folder / "repository.yml").read_text())
        # publish.py imports deploy/updater.py. The publishing job must check out both folders.
        self.assertIn("sparse-checkout: |\n            tools\n            deploy\n", release.split("\n  publish:\n")[1])

    def test_backend_parts_cover_each_method_once(self):
        listing = "A.Z\nA.C\nA.B\nA.Z\n\nA.D\nA.A\n"
        parts = [backend_tests.select_methods(listing, part, 3) for part in (1, 2, 3)]
        self.assertEqual(parts, [["A.A", "A.D"], ["A.B", "A.Z"], ["A.C"]])
        for empty in ("", "  \n", "A.A"):
            with self.assertRaises(SystemExit):
                backend_tests.select_methods(empty, 2, 3)

    def test_backend_results_require_every_selected_method(self):
        case = '<test type="A" method="B" result="Pass"/>'
        report = ET.fromstring(f"<tests>{case}{case}</tests>")
        backend_tests.verify(["A.B"], report)
        for methods in (["A.B", "A.C"], ["A.C"]):
            with self.assertRaisesRegex(SystemExit, "Missing methods"):
                backend_tests.verify(methods, report)
        report[0].set("result", "Skip")
        with self.assertRaisesRegex(SystemExit, "Skip"):
            backend_tests.verify(["A.B"], report)

    def test_diagnostic_tools_fail_closed(self):
        lint = json.dumps([{"filePath": str(ci.WEB / "one.ts"), "messages": []}])

        def result(code, text):
            return subprocess.CompletedProcess([], code, text)

        for index in (0, 1):
            for bad in (FileNotFoundError(), result(-9, ""), result(0, "unreadable"), result(1, lint if index == 0 else "")):
                tools = [result(0, lint), result(0, "")]
                tools[index] = bad
                with self.subTest(index=index, bad=bad), patch.object(subprocess, "run", side_effect=tools), \
                        redirect_stdout(io.StringIO()), self.assertRaises((FileNotFoundError, SystemExit, ValueError)):
                    ci.frontend()

    def test_image_selection_covers_all_local_copy_sources(self):
        for dockerfile in (r.ROOT / "deploy").glob("*.Dockerfile"):
            ci.check_copy(dockerfile)
        self.write("test.Dockerfile", "COPY VERSION another/input ./")
        with self.assertRaises(ValueError):
            ci.check_copy(self.tree / "test.Dockerfile")

    def test_exact_diagnostic_baseline(self):
        text = "Unexpected any. Specify a different type."
        item = ("lib/auth.ts", 2, "@typescript-eslint/no-explicit-any", text)
        lint = [{"filePath": str(ci.WEB / item[0]), "messages": [
            {"ruleId": item[2], "severity": 2, "message": text, "line": 1}]}]
        with redirect_stdout(io.StringIO()):
            counts = ci.diagnostics(json.dumps(lint), "lib/auth.ts(1,1): error TS2345: test\n  detail")
        self.assertEqual(counts[item], 1)
        self.assertEqual(counts["lib/auth.ts", 2, "TS2345", "test\n  detail"], 1)
        ci.check_baseline(ci.BASELINE.copy())
        for replacement in (None, ("other.ts", *item[1:]), (*item[:3], "different error")):
            changed = ci.BASELINE.copy()
            changed[item] -= 1
            if replacement:
                changed[replacement] += 1
            with self.assertRaises(SystemExit):
                ci.check_baseline(changed)

    def test_order_of_a_union_does_not_change_a_known_type_error(self):
        text = "Argument of type '{{ id: string | undefined; }}' is not assignable to type '{}'."
        self.assertEqual(ci.union_order(text.format("string | A[] | B")), ci.union_order(text.format("B | string | A[]")))
        self.assertNotEqual(ci.union_order(text.format("string | A[]")), ci.union_order(text.format("string | B")))

    def test_edits_above_a_known_diagnostic_do_not_change_it(self):
        text = "Error: Avoid this\n\nfile.tsx:{0}:5\n> {0} |     setPage({1})\n      |     ^"
        self.assertEqual(ci.diagnostic_text(text.format(9, 1)), ci.diagnostic_text(text.format(123, 1)))
        self.assertNotEqual(ci.diagnostic_text(text.format(9, 1)), ci.diagnostic_text(text.format(9, 2)))

    def test_harmless_content_passes(self):
        self.write("ok.md", "# One\n\n## Two words, *more*\n\na@example.test b@sub.example.com 203.0.113.7 1.10.0.1.2\n"
                   "[in](#two-words-more) [site](https://example.org/x#y)\n```\n[not](a-link)\n```\n")
        self.write(".env.example", "A=\n")
        self.assertEqual([], r.check_tree(self.tree))


class ImageSources(unittest.TestCase):
    def setUp(self):
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory()))
        self.enterContext(redirect_stdout(io.StringIO()))
        self.cache = sources.Cache(self.root)
        self.archive = self.root / "sources.tar"
        self.row = dict(name="example", source=["debian", "example", "1"], notice="notices/example")
        self.images = {"web": dict(digest="sha256:" + "a" * 64, packages=[self.row])}
        self.enterContext(patch.object(sources, "inventory", return_value=(self.images, {"notices/example": b"MIT"})))
        sources.collect(self.cache, None)
        checksum = hashlib.sha256(b"source").hexdigest()
        self.files = {"example_1.dsc": f"Source: example\nVersion: 1\nChecksums-Sha256:\n {checksum} 6 file.tar\n".encode(),
                      "file.tar": b"source"}
        self.enterContext(patch.object(sources, "source_files", side_effect=lambda cache, src:
                                       {"MIT.txt": b"MIT"} if src[0] == "github" else self.files))
        sources.fetch(self.cache)
        sources.bundle(self.cache, self.archive)

    def test_repeatable(self):
        sources.verify(self.archive, None)
        first = self.archive.read_bytes()
        sources.bundle(self.cache, self.archive)
        self.assertEqual(first, self.archive.read_bytes())

    def test_missing_source_even_with_new_sums(self):
        del self.files["file.tar"]
        sources.fetch(self.cache)
        sources.bundle(self.cache, self.archive)
        with self.assertRaisesRegex(ValueError, "Missing source"):
            sources.verify(self.archive, None)

    def test_wrong_checksum(self):
        self.archive.write_bytes(self.archive.read_bytes().replace(b"source\x00", b"broken\x00"))
        with self.assertRaisesRegex(ValueError, "checksum"):
            sources.verify(self.archive, None)

    def test_changed_digest(self):
        self.images["web"]["digest"] = "sha256:" + "b" * 64
        with self.assertRaisesRegex(ValueError, "digest"):
            sources.verify(self.archive, None)

    def test_missing_license(self):
        (self.root / "notices.json").write_text("{}")
        with self.assertRaisesRegex(ValueError, "Missing license text"):
            sources.bundle(self.cache, self.archive)

    def test_unsafe_archive_paths_and_links(self):
        for path in ("../escape", "/absolute", "a/../outside", "link"):
            with tarfile.open(self.archive, "w") as archive:
                entry = tarfile.TarInfo(path)
                if path == "link":
                    entry.type = tarfile.SYMTYPE
                    entry.linkname = "/outside"
                archive.addfile(entry)
            with self.assertRaisesRegex(ValueError, "Unsafe archive path|Invalid archive entry"):
                sources.verify(self.archive, None)

    def test_static_sources_are_required(self):
        for field in ("Built-Using", "Static-Built-Using"):
            self.row[field] = [["debian", "static", "1"]]
            sources.collect(self.cache, None)
            with self.assertRaisesRegex(ValueError, "Missing source"):
                sources.bundle(self.cache, self.archive)
            del self.row[field]


class ImagePackages(unittest.TestCase):
    def packages(self, status, image="web"):
        files = {"var/lib/dpkg/status": status.encode(), "usr/share/doc/a/copyright": b"License: MIT\n"}
        found = []
        try:
            for row in sources.packages(image, files, {}, {}):
                found.append(row)
        except (ValueError, KeyError) as error:
            if "third-party-licenses" not in str(error):
                raise
        return found

    def test_only_removed_packages_are_skipped(self):
        for state in ("install ok installed", "hold ok installed"):
            self.assertEqual(["a"], [p["name"] for p in self.packages(f"Package: a\nStatus: {state}\nVersion: 1\n")])
        for state in ("deinstall ok config-files", "purge ok not-installed"):
            self.assertEqual([], self.packages(f"Package: a\nStatus: {state}\n"))
        for state in ("install ok half-configured", "install ok unpacked", "install reinstreq installed", ""):
            with self.assertRaisesRegex(ValueError, "not completely installed"):
                self.packages(f"Package: a\nStatus: {state}\nVersion: 1\n")

    def test_built_using_uses_the_archive_of_the_package(self):
        entry = "Package: a\nStatus: install ok installed\nVersion: 1\nStatic-Built-Using: {} (= 2)\n"
        for image, kind in (("api", "ubuntu"), ("web", "debian")):
            self.assertEqual([[kind, "rust-x", "2"]], self.packages(entry.format("rust-x"), image)[0]["Static-Built-Using"])
        with self.assertRaisesRegex(ValueError, "need review"):
            self.packages(entry.format("golang-x"))

    def test_locked_images_have_pinned_sources(self):
        lock = json.loads((sources.ROOT / "deploy/images.lock").read_text())
        for image, digest in lock["platforms"]["linux/amd64"].items():
            sources.pinned({"postgres": "postgres", "caddy": "caddy-docker"}[image.split(":")[0]], digest)
        with self.assertRaisesRegex(ValueError, "Pin sources for node 99.0.0"):
            sources.pinned("node", "99.0.0")

    def test_backslash_in_image_path(self):
        def tar(name):
            raw = io.BytesIO()
            with tarfile.open(fileobj=raw, mode="w") as archive:
                archive.addfile(tarfile.TarInfo(name))
            return raw.getvalue()
        sources.layer({}, tar("etc/system-a\\x2db.slice"))
        with self.assertRaisesRegex(ValueError, "Unsafe"):
            sources.layer({}, tar("etc/..\\/../../x"))


class Publication(unittest.TestCase):
    tag = "v1.2.3"
    commit = "a" * 40

    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        for directory, name in (("dist", "styrimp-1.2.3.tgz"), ("images", "styrimp-images-1.2.3-amd64.tar.gz"),
                                ("images", "styrimp-sources-1.2.3-amd64.tar")):
            archive = self.root / directory / name
            archive.parent.mkdir(exist_ok=True)
            archive.write_bytes(b"fixture")
            archive.with_name(name + ".sha256").write_text(hashlib.sha256(b"fixture").hexdigest() + "  " + name + "\n")
        self.reset()
        self.enterContext(patch.object(publish, "gh", self.gh))
        self.sleep = self.enterContext(patch.object(publish.time, "sleep"))

    def reset(self):
        self.refs = {self.tag: self.commit}
        self.releases = {"v0.4.20": dict(id=45, tag_name="v0.4.20", draft=False, prerelease=False,
                                          assets=[dict(name="styrimp-0.4.20.tar.gz" + suffix, state="uploaded", id=number, size=100,
                                                       digest="sha256:" + "a" * 64)
                                                  for number, suffix in ((46, ""), (47, ".sha256"))])}
        self.writes = []
        self.stop = None

    def gh(self, command, *args):
        if command == "release":
            self.assertEqual(args[0], "create")
            tag = args[1]
            self.assertIn("--draft", args)
            files = [Path(name) for name in args[2:args.index("--draft")]]
            assets = [dict(name=f.name, state="uploaded", digest="sha256:" + hashlib.sha256(f.read_bytes()).hexdigest()) for f in files]
            self.releases[tag] = dict(id=len(self.releases) + 1, tag_name=tag, target_commitish=args[args.index("--target") + 1],
                                      draft=True, prerelease="--prerelease" in args, assets=assets)
            self.writes.append("draft " + tag)
        elif "--slurp" in args:
            return json.dumps([list(self.releases.values())])
        elif "/matching-refs/" in args[0]:
            return json.dumps([{"ref": "refs/tags/" + tag, "object": {"type": "commit", "sha": sha}}
                               for tag, sha in self.refs.items()])
        else:
            self.assertIn("draft=false", args)
            release = next(r for r in self.releases.values() if args[0].endswith("/" + str(r["id"])))
            release["draft"] = False
            tag = release["tag_name"]
            self.refs[tag] = release["target_commitish"]
            self.writes.append("publish " + tag)
        if self.stop == len(self.writes):
            raise InterruptedError()

    def run_release(self, private=True):
        images = publish.include_images({"repository": {"private": private}})
        publish.publish(self.tag, self.commit, images, self.root)

    def test_source_archive_transition(self):
        for version, suffix in (("0.4.5", "tar.gz"), ("0.4.19", "tar.gz"), ("0.4.20", "tar.gz"),
                                ("0.4.21", "tgz"), ("0.4.22", "tgz"), ("0.10.0", "tgz"), ("1.0.0", "tgz")):
            with self.subTest(version=version), tempfile.TemporaryDirectory() as folder:
                self.tag = "v" + version
                self.reset()
                self.root = Path(folder)
                dist = self.root / "dist"
                dist.mkdir()
                name = f"styrimp-{version}.{suffix}"
                archive = dist / name
                archive.write_bytes(b"fixture")
                digest = hashlib.sha256(archive.read_bytes()).hexdigest()
                checksum = dist / (name + ".sha256")
                checksum.write_text(f"{digest}  wrong-name\n")
                with self.assertRaisesRegex(SystemExit, "Checksum mismatch"):
                    self.run_release(False)
                self.assertEqual(self.writes, [])
                checksum.write_text(f"{digest}  {name}\n")
                preparation = self.releases.pop("v0.4.20")
                if suffix == "tgz":
                    for previous in (None, dict(preparation, draft=True), dict(preparation, prerelease=True),
                                     dict(preparation, assets=preparation["assets"][:1]),
                                     *(dict(preparation, assets=[dict(preparation["assets"][0], **{field: None}), preparation["assets"][1]])
                                       for field in ("id", "size", "digest"))):
                        if previous:
                            self.releases["v0.4.20"] = previous
                        with self.assertRaisesRegex(SystemExit, "Publish v0.4.20"):
                            self.run_release(False)
                        self.assertEqual(self.writes, [])
                    self.releases["v0.4.20"] = preparation
                self.run_release(False)
                self.assertEqual([a["name"] for a in self.releases[self.tag]["assets"]], [name, name + ".sha256"])

    def test_interruption_after_each_write_and_repeated_success(self):
        expected = ["draft v1.2.3", "draft images-v1.2.3", "publish images-v1.2.3", "publish v1.2.3"]
        for stop in range(5):
            self.reset()
            if stop:
                self.stop = stop
                with self.assertRaises(InterruptedError):
                    self.run_release()
            self.run_release()
            self.run_release()
            self.assertEqual(self.writes, expected)

    def test_conflict_detected_before_any_change(self):
        for conflict in ("tag", "files", "checksum", "target"):
            self.reset()
            self.stop = 2 if conflict == "target" else 1
            with self.assertRaises(InterruptedError):
                self.run_release()
            draft = self.releases["images-" + self.tag if conflict == "target" else self.tag]
            if conflict == "tag":
                self.refs[self.tag] = "b" * 40
            elif conflict == "files":
                draft["assets"][0]["name"] = "other"
            elif conflict == "checksum":
                draft["assets"][1]["digest"] = "wrong"
            else:
                draft["target_commitish"] = "main"
            with self.assertRaises(SystemExit):
                self.run_release()
            self.assertEqual(self.writes, ["draft v1.2.3", "draft images-v1.2.3"][:self.stop])

    def test_a_late_repeat_never_replaces_a_newer_release(self):
        newer = dict(id=99, tag_name="v1.10.0", target_commitish="main", draft=False, prerelease=False, assets=[])
        for stop in (1, 3):
            self.reset()
            self.stop = stop
            with self.assertRaises(InterruptedError):
                self.run_release()
            self.releases["v1.10.0"] = newer
            with self.assertRaises(SystemExit):
                self.run_release()
            self.assertEqual(len(self.writes), stop)
            self.assertTrue(self.releases[self.tag]["draft"])
        self.reset()
        self.run_release()
        self.releases["v1.10.0"] = newer
        self.run_release()

    def test_a_newer_release_between_drafts_stops_the_next_write(self):
        newer = dict(id=99, tag_name="v1.10.0", target_commitish="main", draft=False, prerelease=False, assets=[])

        def gh(*args):
            result = self.gh(*args)
            if args[0] == "release":
                self.releases["v1.10.0"] = newer
            return result

        with patch.object(publish, "gh", gh), self.assertRaises(SystemExit):
            self.run_release()
        self.assertEqual(self.writes, ["draft v1.2.3"])

    def test_waits_until_github_lists_each_write(self):
        def delayed(reads):
            def gh(*args):
                if "--slurp" not in args:
                    before = json.dumps([list(self.releases.values())])
                    result = self.gh(*args)
                    if args[0] == "release" or "PATCH" in args:
                        stale.append([before, reads])
                    return result
                if stale and stale[-1][1]:
                    stale[-1][1] -= 1
                    return stale[-1][0]
                return self.gh(*args)
            return gh

        for private in (False, True):
            self.reset()
            stale = []
            with patch.object(publish, "gh", delayed(3)):
                self.run_release(private)
            self.assertEqual(self.writes[-1], "publish v1.2.3")
            self.assertEqual(len(self.writes), len(set(self.writes)))
        self.reset()
        stale = []
        with patch.object(publish, "gh", delayed(99)), self.assertRaisesRegex(SystemExit, "missing"):
            self.run_release(False)
        self.assertEqual(self.writes, ["draft v1.2.3"])

    def test_a_newer_prerelease_does_not_block(self):
        self.releases["v1.10.0"] = dict(id=99, tag_name="v1.10.0", target_commitish="main", draft=False, prerelease=True, assets=[])
        self.run_release()
        self.assertEqual(self.writes[-1], "publish v1.2.3")

    def test_companion_needs_both_archives_and_checksums(self):
        folder = self.root / "images"
        for path in list(folder.iterdir()):
            saved = path.rename(self.root / path.name)
            with self.assertRaises(SystemExit):
                self.run_release()
            saved.rename(path)
        (folder / "extra").write_bytes(b"unexpected")
        with self.assertRaises(SystemExit):
            self.run_release()
        self.assertEqual([], self.writes)

    def test_public_release_needs_no_image_artifact(self):
        (self.root / "images").rename(self.root / "unavailable")
        self.run_release(private=False)
        self.assertEqual(self.writes, ["draft v1.2.3", "publish v1.2.3"])


if __name__ == "__main__":
    unittest.main()
