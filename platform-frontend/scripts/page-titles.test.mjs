import assert from "node:assert/strict"
import { globSync, readFileSync } from "node:fs"
import test from "node:test"

test("every page names itself in the browser tab", () => {
  const pages = globSync("app/**/page.tsx", { exclude: ["app/preview/**"] })
  assert.ok(pages.length > 30)
  // These only lead to another page.
  const redirects = ["app/page.tsx", "app/(admin)/msp/page.tsx",
    "app/(admin)/msp/settings/customer-sign-in/guests/page.tsx", "app/(customer)/devices/autopilot/page.tsx"]
  const unnamed = pages.filter(path => {
    const source = readFileSync(path, "utf8")
    if (path === "app/(admin)/msp/customer/report/page.tsx") return !source.includes("export async function generateMetadata(")
    return !redirects.includes(path) && !/^export const metadata = \{ title: "[^"·]+" \}$/m.test(source)
  })
  assert.deepEqual(unnamed, [])
  assert.match(readFileSync("app/layout.tsx", "utf8"), /template: "%s · STYRIMP"/)
})
