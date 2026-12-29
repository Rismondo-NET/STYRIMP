import assert from "node:assert/strict"
import fs from "node:fs"
import { test } from "node:test"
import vm from "node:vm"
import { filesIn, root } from "./check-css-classes.mjs"

test("screens show the STYRIMP name and never the earlier one", () => {
  for (const directory of ["app", "components", "lib"]) {
    for (const file of filesIn(`${root}/${directory}`, [".tsx", ".ts", ".mjs", ".css"]).filter((name) => !name.endsWith(".test.mjs"))) {
      assert.doesNotMatch(fs.readFileSync(file, "utf8").replace(/skye-theme|skye-client-secrets:v1/g, ""), /skye/i, file)
    }
  }
  assert.match(fs.readFileSync(`${root}/app/layout.tsx`, "utf8"), /default: "STYRIMP"/)
})

test("sign-in, page description and README carry the current tagline", () => {
  const tagline = "Your inbox isn't a service portal."
  for (const file of ["components/LoginView.tsx", "app/layout.tsx", "../README.md"]) {
    assert.ok(fs.readFileSync(`${root}/${file}`, "utf8").includes(tagline), file)
  }
})

test("the pre-paint script migrates the saved theme once and respects later choices", () => {
  const toggle = fs.readFileSync(`${root}/components/ThemeToggle.tsx`, "utf8")
  const layout = fs.readFileSync(`${root}/app/layout.tsx`, "utf8")
  const script = layout.match(/const themeInitScript = `([^`]+)`/)[1]
  assert.match(toggle, /THEME_STORAGE_KEY = "styrimp-theme"/)
  for (const value of ["light", "dark", "system"]) {
    assert.match(toggle, new RegExp(`value: "${value}"`))
    const stored = new Map([["skye-theme", value]])
    const documentElement = { dataset: {}, removeAttribute() { delete this.dataset.theme } }
    const localStorage = { getItem: key => stored.get(key) ?? null, setItem: (key, v) => stored.set(key, v) }
    const init = () => vm.runInNewContext(script, { window: { localStorage }, document: { documentElement } })
    init()
    assert.equal(stored.get("styrimp-theme"), value)
    assert.equal(documentElement.dataset.theme, value === "system" ? undefined : value)
    stored.set("styrimp-theme", "system")
    stored.set("skye-theme", "dark")
    init()
    assert.equal(documentElement.dataset.theme, undefined)
  }
})

test("the public tree and frontend sources contain no legacy product artwork", () => {
  const removed = /\/product-icons\/|\/microsoft-[\w-]+\.(?:png|jpg|svg)/i
  for (const file of filesIn(root + "/public", [""])) assert.doesNotMatch(file, removed)
  for (const folder of ["app", "components", "lib"]) {
    for (const file of filesIn(root + "/" + folder, [".tsx", ".ts", ".css", ".mjs"])) {
      const source = fs.readFileSync(file, "utf8")
      assert.doesNotMatch(source, removed, file)
      if (!file.endsWith("/LoginButton.tsx")) assert.doesNotMatch(source, /var\(--brand-microsoft-/, file)
    }
  }
})
