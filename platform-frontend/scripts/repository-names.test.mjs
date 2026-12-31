// Checks that read the whole repository. The repository job runs them for every change, without npm packages.
import assert from "node:assert/strict"
import { execFileSync, spawnSync } from "node:child_process"
import fs from "node:fs"
import { test } from "node:test"
import { fileURLToPath } from "node:url"

const root = fileURLToPath(new URL("..", import.meta.url))

// Compatibility boundaries and their regression tests. See docs/INSTALL.md.
const legacyFiles = new Set([
  "docs/INSTALL.md",
  "deploy/backups.py", "deploy/docker-compose.yml", "deploy/guest.py", "deploy/images.py",
  "deploy/installer.py", "deploy/lib.sh", "deploy/update-steps.sh", "deploy/updater.py",
  "deploy/styrimp-certificate.path", "deploy/styrimp-certificate.service",
  "deploy/styrimp-settings.path", "deploy/styrimp-settings.service",
  "deploy/styrimp-updater.path", "deploy/styrimp-updater.service",
  "deploy/tests/certificate_test.py", "deploy/tests/compose-environment_test.py",
  "deploy/tests/images_test.py", "deploy/tests/installer_test.py",
  "deploy/tests/settings_test.py", "deploy/tests/updater_test.py",
  "platform-frontend/app/layout.tsx", "platform-frontend/lib/client-secrets/store.mjs",
  "platform-frontend/lib/client-secrets/store.test.mjs", "platform-frontend/scripts/brand.test.mjs", "platform-frontend/scripts/repository-names.test.mjs",
  "src/Platform.Core/Services/EncryptedClientSecretStore.cs", "src/Platform.Core/Services/SmtpPasswordStore.cs",
])

test("legacy identifiers stay within their compatibility boundaries", () => {
  // Works in a checkout and in an unpacked release. Internal files are not published and not checked.
  const internal = ["", "docs/"].flatMap(folder => {
    const list = `${root}/../${folder}.gitattributes`
    return (fs.existsSync(list) ? fs.readFileSync(list, "utf8") : "").split("\n")
      .filter(line => line.endsWith(" export-ignore")).map(line => `:(exclude)${folder}${line.slice(1, line.indexOf(" "))}`)
  })
  const paths = execFileSync("git", ["grep", "--no-index", "--exclude-standard", "-Ilzi", "skye", "--", ".", ...internal], {
    cwd: root + "/..", encoding: "utf8",
  }).split("\0").filter(Boolean)
  assert.deepEqual(paths.filter(file => !legacyFiles.has(file)), [])
})

test("sign-in, page description and README carry the current tagline", () => {
  const tagline = "Your inbox isn't a service portal."
  for (const file of ["components/LoginView.tsx", "app/layout.tsx", "../README.md"]) {
    assert.ok(fs.readFileSync(`${root}/${file}`, "utf8").includes(tagline), file)
  }
})

test("no file carries an earlier tagline", () => {
  const stale = spawnSync("git", ["grep", "--no-index", "--exclude-standard", "-Ili", "-e", "requests in\\.", "-e", "services out", "--", ".", ":(exclude)platform-frontend/scripts/repository-names.test.mjs"], {
    cwd: root + "/..", encoding: "utf8",
  })
  // Git answers 1 when nothing matches.
  assert.equal(stale.status, 1, stale.stdout + stale.stderr)
})
