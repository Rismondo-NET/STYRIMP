import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import test from "node:test"
import vm from "node:vm"
import ts from "typescript"

// Exercise the real callbacks without performing an OIDC exchange.
const { outputText } = ts.transpileModule(readFileSync(new URL("../lib/auth.ts", import.meta.url), "utf8"), {
  compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022 },
})
let configure
vm.runInNewContext(outputText, {
  Buffer, exports: {}, process: { env: { AZURE_AD_TENANT_ID: "test", AZURE_AD_CLIENT_ID: "test" } },
  require(name) {
    if (name === "next/headers" || name === "./customer-auth") return {}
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
