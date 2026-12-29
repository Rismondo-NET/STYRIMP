import assert from "node:assert/strict"
import { globSync, readFileSync } from "node:fs"
import test from "node:test"

test("every page names itself in the browser tab", () => {
  const pages = globSync("app/**/page.tsx", { exclude: ["app/preview/**"] })
  assert.ok(pages.length > 30)
  // Pages that only redirect have nothing to name.
  const unnamed = pages.filter(path => {
    const source = readFileSync(path, "utf8")
    return /return </.test(source) && !/^export const metadata = \{ title: "[^"·]+" \}$/m.test(source)
  })
  assert.deepEqual(unnamed, [])
  assert.match(readFileSync("app/layout.tsx", "utf8"), /template: "%s · STYRIMP"/)
})
