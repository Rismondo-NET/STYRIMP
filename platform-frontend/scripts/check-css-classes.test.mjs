import assert from "node:assert/strict"
import fs from "node:fs"
import os from "node:os"
import path from "node:path"
import { test } from "node:test"
import { check, collectClasses } from "./check-css-classes.mjs"

function project(source, css, run) {
  const root = fs.mkdtempSync(path.join(os.tmpdir(), "styrimp-css-test-"))
  try {
    fs.mkdirSync(path.join(root, "app"))
    fs.mkdirSync(path.join(root, "components"))
    fs.writeFileSync(path.join(root, "tsconfig.json"), JSON.stringify({ compilerOptions: { jsx: "preserve" } }))
    fs.writeFileSync(path.join(root, "app", "page.tsx"), source)
    fs.writeFileSync(path.join(root, "app", "globals.css"), css)
    run(root)
  } finally { fs.rmSync(root, { recursive: true, force: true }) }
}

test("checks class maps, helpers, conditional states, and finite templates", () => {
  project(`
    const variants = { primary: "button primary", secondary: "button secondary" }
    function state(active: boolean) { return active ? "active" : "idle" }
    function cn(...values: unknown[]) { return values.filter(Boolean).join(" ") }
    function Page({ tone }: { tone: "success" | "error" }) {
      return <div className={cn(variants[tone === "success" ? "primary" : "secondary"], state(true), \`notice-\${tone}\`, true && "ready")} />
    }
  `, ".button {} .primary {} .secondary {} .active {} .idle {} .notice-success {} .notice-error {} .ready {}", root => {
    assert.equal(check(root), true)
    assert.equal(collectClasses(root).used.has("true"), false)
  })
})

test("fails for a missing literal class", () => {
  project('<div className="new-class" />', "", root => assert.equal(check(root), false))
})

test("fails for unused selectors, including inside media queries", () => {
  project('<div className="used" />', ".used {} @media (max-width: 600px) { .abandoned {} }", root => assert.equal(check(root), false))
})

test("fails closed for an unbounded dynamic class", () => {
  project('function Page({ tone }: { tone: string }) { return <div className={`notice-${tone}`} /> }', ".notice-success {}", root => {
    assert.equal(check(root), false)
    assert.ok(collectClasses(root).unresolved.size)
  })
})

test("allows forwarded className props and checks their call sites", () => {
  project('function Box({ className }: { className: string }) { return <div className={className} /> } const page = <Box className="box" />', ".box {}", root => assert.equal(check(root), true))
})

test("allows next/font generated classes alongside authored classes", () => {
  project('import { IBM_Plex_Sans } from "next/font/google"; const font = IBM_Plex_Sans({}); const page = <div className={`${font.variable} shell`} />', ".shell {}", root => assert.equal(check(root), true))
})

test("allows the generated class of a local font", () => {
  project('import localFont from "next/font/local"; const font = localFont({ src: "./a.woff2" }); const page = <div className={`${font.variable} shell`} />', ".shell {}", root => assert.equal(check(root), true))
})

test("still rejects unknown object class expressions", () => {
  project('const unknown = getTheme(); const page = <div className={unknown.variable} />', "", root => assert.equal(check(root), false))
})

test("allows local CSS module classes while checking global classes in the same component", () => {
  project('import styles from "./Page.module.css"; const page = <div className={`${styles.local} global`} />', ".global {}", root => {
    fs.writeFileSync(path.join(root, "app", "Page.module.css"), ".local {}")
    assert.equal(check(root), true)
    fs.writeFileSync(path.join(root, "app", "globals.css"), "")
    assert.equal(check(root), false)
  })
})
