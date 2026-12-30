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
let configure, mode = null, refreshed
vm.runInNewContext(outputText, {
  Buffer, URLSearchParams, fetch: async () => ({ ok: true, json: async () => refreshed }), exports: {}, process: { env: { AZURE_AD_TENANT_ID: "test", AZURE_AD_CLIENT_ID: "test" } },
  require(name) {
    if (name === "next/headers") return { headers: async () => ({ get: () => mode }) }
    if (name === "./sign-in-return") return returns
    if (name === "./customer-auth") return { customerCookies: () => ({}) }
    if (name === "next-auth") return { __esModule: true, default: factory => { configure = factory; return {} } }
    if (name === "@/lib/client-secrets/store.mjs") return { readMspApp: async () => ({ clientId: "test", clientSecret: "placeholder" }), staffSessionKey: () => "synthetic" }
    throw new Error(name)
  },
})
const jwt = claims => `x.${Buffer.from(JSON.stringify(claims)).toString("base64url")}.x`
const expires = Date.now() + 3600000

for (const host of [null, "admin", "customer"]) test(`MSP roles at callback, cookie reuse and refresh on ${host ?? "shared"} host`, async () => {
  mode = host
  const { callbacks } = await configure()
  for (const roles of [undefined, [], ["Customer.Admin"], ["Partner.Unknown"], ["Partner.Admin"], ["Partner.DeviceOperator"]]) {
    const allowed = host !== "customer" && ["Partner.Admin", "Partner.DeviceOperator"].includes(roles?.[0])
    const accessToken = jwt({ roles })
    const account = { id_token: jwt({ oid: "user", roles: ["Partner.Admin"] }), access_token: accessToken, expires_at: expires / 1000 }
    const token = await callbacks.jwt({ token: {}, account })
    const old = { accessToken, roles: ["Partner.Admin"], accessTokenExpiresAt: expires }
    const reused = await callbacks.jwt({ token: old })
    refreshed = { access_token: accessToken, expires_in: 3600 }
    const renewed = await callbacks.jwt({ token: { accessToken: jwt({ roles: ["Partner.Admin"] }), refreshToken: "test", accessTokenExpiresAt: 1 } })
    for (const result of [token, reused, renewed]) {
      if (!allowed) assert.equal(result, null)
      else assert.deepEqual([...result.roles], roles)
    }
    if (allowed) {
      const session = await callbacks.session({ session: { user: {} }, token })
      assert.equal(session.user.oid, "user")
      assert.deepEqual([...session.user.roles], roles)
    }
  }
  if (host === "customer") {
    const baseUrl = "https://customers.example.test"
    for (const url of ["/msp", "/signed-in", "//elsewhere.test", "https://elsewhere.test/login"])
      assert.equal(callbacks.redirect({ baseUrl, url }), baseUrl + "/login")
  }
})
