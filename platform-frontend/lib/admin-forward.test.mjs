import assert from "node:assert/strict"
import fs from "node:fs"
import path from "node:path"
import test from "node:test"
import { forwardedAddress } from "./admin-forward.ts"
import { ADMIN_PREFIX } from "./navigation.ts"

const go = (address) => forwardedAddress("https://console.example.test" + address, ADMIN_PREFIX)

test("an old page address leads to the same page below /msp with its query", () => {
  assert.equal(go("/admin"), "/msp")
  assert.equal(go("/admin/orders?customerId=a%26b&requestId=r%262"), "/msp/orders?customerId=a%26b&requestId=r%262")
  assert.equal(go("/admin/settings/price-lists"), "/msp/settings/price-lists")
  assert.equal(go("/admin/customers/%C3%A4%2Fb?x=1#top"), "/msp/customers/%C3%A4%2Fb?x=1")
})

test("a crafted address never leaves the host", () => {
  for (const address of ["//evil.example", "/admin//evil.example", "/admin///evil.example/x", "/admin/\\evil.example", "/admin/%2F%2Fevil.example"]) {
    const target = go(address)
    assert.match(target, /^\/msp(\/|$)/, address)
    assert.ok(!target.startsWith("//") && !target.includes("://"), `${address} -> ${target}`)
  }
})

test("no page link in the app still starts with /admin/", () => {
  const found = []
  const walk = (dir) => {
    for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
      const file = path.join(dir, entry.name)
      if (entry.isDirectory()) { if (!["node_modules", ".next", "api"].includes(entry.name) || dir !== "app") walk(file); continue }
      if (!/\.(ts|tsx)$/.test(entry.name)) continue
      // Page addresses only: API routes (/api/…/admin/…) and API calls built from "admin/" stay.
      for (const line of fs.readFileSync(file, "utf8").split("\n")) if (/["'`]\/admin(["'`/?]|$)/.test(line)) found.push(`${file}: ${line.trim()}`)
    }
  }
  for (const dir of ["app", "components", "lib"]) walk(dir)
  assert.deepEqual(found.filter((line) => !line.includes("app/admin/")), [])
})
