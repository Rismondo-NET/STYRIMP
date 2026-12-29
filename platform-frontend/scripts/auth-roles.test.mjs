import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import test from "node:test"
import * as returns from "../lib/sign-in-return.ts"
import vm from "node:vm"
import ts from "typescript"

// Exercise the real callbacks without performing an OIDC exchange.
const { outputText } = ts.transpileModule(readFileSync(new URL("../lib/auth.ts", import.meta.url), "utf8"), {
  compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022 },
})
let configure, guestOnly = false
vm.runInNewContext(outputText, {
  Buffer, exports: {}, process: { env: { AZURE_AD_TENANT_ID: "test", AZURE_AD_CLIENT_ID: "test" } },
  require(name) {
    if (name === "next/headers") return { headers: async () => ({ get: () => guestOnly ? "customer" : null }) }
    if (name === "./sign-in-return") return returns
    if (name === "./customer-auth") return { customerCookies: () => ({}) }
    if (name === "next-auth") return { __esModule: true, default: factory => { configure = factory; return {} } }
    if (name === "@/lib/client-secrets/store.mjs") return { readCurrentClientSecret: async () => ({ value: "placeholder" }) }
    throw new Error(name)
  },
})
const { callbacks } = await configure()
const jwt = claims => `x.${Buffer.from(JSON.stringify(claims)).toString("base64url")}.x`

test("sign-in uses identity from the ID token and roles only from the access token", async () => {
  for (const roles of [undefined, [], ["Customer.Viewer"]]) {
    const account = { id_token: jwt({ oid: "user", roles: ["Customer.Admin"] }), access_token: jwt({ roles }), expires_at: Date.now() / 1000 + 3600 }
    const token = await callbacks.jwt({ token: {}, account })
    const session = await callbacks.session({ session: { user: {} }, token })
    assert.equal(session.user.oid, "user")
    assert.deepEqual([...session.user.roles], roles ?? [])
  }
})

test("guest callback keeps returns local and refuses partner roles", async () => {
  guestOnly = true
  const { callbacks } = await configure()
  const baseUrl = "https://customers.example.test"
  for (const url of ["/msp", "//elsewhere.test", "https://elsewhere.test/login", baseUrl + "/admin"])
    assert.equal(callbacks.redirect({ baseUrl, url }), baseUrl + "/signed-in")
  assert.equal(callbacks.redirect({ baseUrl, url: "/login" }), baseUrl + "/login")
  for (const role of ["Partner.Admin", "Partner.DeviceOperator", "Customer.Viewer"]) {
    const account = { access_token: jwt({ roles: [role] }), expires_at: Date.now() / 1000 + 3600 }
    const token = await callbacks.jwt({ token: {}, account })
    assert.equal(token === null, role.startsWith("Partner."))
  }
})
