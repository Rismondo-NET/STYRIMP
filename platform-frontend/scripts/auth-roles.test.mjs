import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import test from "node:test"
import * as returns from "../lib/sign-in-return.ts"
import * as roleChecks from "../lib/roles.ts"
import * as store from "../lib/client-secrets/store.mjs"
import vm from "node:vm"
import ts from "typescript"

// Exercise the real callbacks without performing an OIDC exchange.
const { outputText } = ts.transpileModule(readFileSync(new URL("../lib/auth.ts", import.meta.url), "utf8"), {
  compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022 },
})
const tenant = "00000000-0000-4000-8000-000000000001"
const member = { tid: tenant, acct: "0", oid: "00000000-0000-4000-8000-000000000003" }
const syncs = []
let configure, mode = null, refreshed, confirmBy
vm.runInNewContext(outputText, {
  console: { warn() {} }, Buffer, URL, URLSearchParams, fetch: async () => ({ ok: true, json: async () => refreshed }), exports: {}, process: { env: { AZURE_AD_TENANT_ID: tenant, AZURE_AD_CLIENT_ID: "test" } },
  require(name) {
    if (name === "next/headers") return { headers: async () => ({ get: () => mode }) }
    if (name === "./api") return { getPlatformApiUrl: () => "http://api" }
    if (name === "./finish-sign-in") return { finishSignIn: async (...args) => { syncs.push(args); return { state: "ready" } } }
    if (name === "./roles") return roleChecks
    if (name === "./sign-in-return") return returns
    if (name === "./customer-auth") return { customerCookies: () => ({}) }
    if (name === "next-auth") return { __esModule: true, default: factory => { configure = factory; return {} } }
    if (name === "@/lib/client-secrets/store.mjs") return { ...store, readMspApp: async () => ({ clientId: "test", clientSecret: "placeholder", confirmBy }), staffSessionKey: () => "synthetic" }
    throw new Error(name)
  },
})
const jwt = claims => `x.${Buffer.from(JSON.stringify(claims)).toString("base64url")}.x`
const expires = Date.now() + 3600000

for (const host of [null, "admin", "customer"]) test(`MSP roles at callback, cookie reuse and refresh on ${host ?? "shared"} host`, async () => {
  mode = host
  const { callbacks } = await configure()
  const home = "https://sts.windows.net/" + tenant + "/"
  const foreign = "https://login.microsoftonline.com/00000000-0000-4000-8000-000000000002/v2.0"
  const cases = [
    ...[undefined, [], ["Customer.Admin"], ["Partner.Unknown"], ["Partner.Admin", "unknown"]]
      .map(roles => [roles, member, false]),
    ...[["Partner.Admin"], ["Partner.DeviceOperator"]].flatMap(roles => [
      [roles, member, true], [roles, { ...member, acct: 0, idp: home }, true],
      [roles, { ...member, oid: undefined, "http://schemas.microsoft.com/identity/claims/objectidentifier": member.oid }, true],
      ...[{}, { tid: tenant }, { acct: "0" }, { ...member, tid: "other" },
        ...[undefined, "invalid", "00000000-0000-0000-0000-000000000000", [member.oid]].map(oid => ({ ...member, oid, sub: member.oid })),
        { ...member, "http://schemas.microsoft.com/identity/claims/objectidentifier": member.oid },
        ...["1", "00", 2, null, ["0", "0"], ["0", "1"]].map(acct => ({ ...member, acct })),
        ...[foreign, "live.com", [home, foreign], [home, home]].map(idp => ({ ...member, idp })),
        { ...member, "http://schemas.microsoft.com/identity/claims/identityprovider": foreign },
      ].map(claims => [roles, claims, false]),
    ]),
  ]
  for (const [roles, claims, valid] of cases) {
    const allowed = host !== "customer" && valid
    const accessToken = jwt({ ...claims, roles })
    const account = { id_token: jwt({ ...member, sub: "subject", roles: ["Partner.Admin"] }), access_token: accessToken, expires_at: expires / 1000 }
    const entry = callbacks.signIn({ account })
    if (host === "customer" || valid) assert.equal(entry, true)
    else assert.match(entry, /^\/msp\/login\?error=Staff(Membership|Guest|Access)$/)
    syncs.length = 0
    const token = await callbacks.jwt({ token: {}, account })
    assert.equal(syncs.length, allowed ? 1 : 0)
    if (allowed) assert.equal(syncs[0][3], true)
    syncs.length = 0
    const old = { accessToken, roles: ["Partner.Admin"], accessTokenExpiresAt: expires }
    const reused = await callbacks.jwt({ token: old })
    refreshed = { access_token: accessToken, expires_in: 3600 }
    const renewed = await callbacks.jwt({ token: { accessToken: jwt({ ...member, roles: ["Partner.Admin"] }), refreshToken: "test", accessTokenExpiresAt: 1 } })
    assert.equal(syncs.length, 0)
    for (const result of [token, reused, renewed]) {
      if (!allowed) assert.equal(result, null)
      else assert.deepEqual([...result.roles], roles)
    }
    if (allowed) {
      const session = await callbacks.session({ session: { user: {} }, token })
      assert.equal(session.user.oid, member.oid)
      assert.deepEqual([...session.user.roles], roles)
    }
  }
  if (host === "customer") {
    const baseUrl = "https://customers.example.test"
    for (const url of ["/msp", "/signed-in", "//elsewhere.test", "https://elsewhere.test/login"])
      assert.equal(callbacks.redirect({ baseUrl, url }), baseUrl + "/login")
  }
})

test("a refused staff sign-in names its cause and nothing from the token", async () => {
  mode = null
  const baseUrl = "https://console.example.test"
  const { callbacks } = await configure()
  for (const [claims, code] of [[{ tid: tenant }, "StaffMembership"], [{ ...member, acct: ["0", "0"] }, "StaffMembership"],
    [{ ...member, acct: "1" }, "StaffGuest"], [{ ...member, idp: "live.com" }, "StaffAccess"], [{ ...member, roles: [] }, "StaffAccess"]]) {
    const url = callbacks.signIn({ account: { access_token: jwt({ roles: ["Partner.Admin"], ...claims }) } })
    assert.equal(url, "/msp/login?error=" + code)
    // Auth.js sends this address through the redirect callback before the browser sees it.
    for (const sent of [url, baseUrl + url]) assert.equal(callbacks.redirect({ baseUrl, url: sent }), baseUrl + url)
  }
  for (const url of ["/msp/login?error=Other", "/msp/login?error=StaffGuest&returnTo=/msp", "https://elsewhere.test/msp/login?error=StaffGuest"])
    assert.equal(callbacks.redirect({ baseUrl, url }), baseUrl + "/signed-in?staff=1")
})

test("staff sessions follow the directory ID on reuse and renewal, never the subject", async () => {
  mode = "admin"
  const { callbacks } = await configure()
  const claims = { ...member, roles: ["Partner.Admin"] }
  const token = { accessToken: jwt({ ...claims, sub: "first" }), oid: "first", accessTokenExpiresAt: expires }
  assert.equal((await callbacks.jwt({ token })).oid, member.oid)
  const renew = oid => {
    refreshed = { access_token: jwt({ ...claims, sub: "second", oid }), expires_in: 3600 }
    return callbacks.jwt({ token: { ...token, accessTokenExpiresAt: 1, refreshToken: "test" } })
  }
  assert.equal((await renew(member.oid)).oid, member.oid)
  assert.equal(await renew(tenant), null)
  assert.equal(await renew(undefined), null)
})

test("an overdue staff app refuses sign-in, session reuse and renewal before synchronising", async () => {
  mode = "admin"
  confirmBy = "2024-01-01T00:30:00Z"
  const { callbacks } = await configure()
  confirmBy = undefined
  const accessToken = jwt({ ...member, roles: ["Partner.Admin"] })
  const account = { id_token: accessToken, access_token: accessToken, expires_at: expires / 1000 }
  syncs.length = 0
  assert.equal(callbacks.signIn({ account }), false)
  assert.equal(await callbacks.jwt({ token: {}, account }), null)
  for (const accessTokenExpiresAt of [1, expires])
    assert.equal(await callbacks.jwt({ token: { accessToken, accessTokenExpiresAt, refreshToken: "test" } }), null)
  assert.equal(syncs.length, 0)
})

test("the staff login and Auth.js endpoints explain or refuse a pending return without exposing failure details", async () => {
  const error = new store.MspRollbackPendingError("synthetic private detail")
  const refuse = async () => { throw error }
  function load(path) {
    const { outputText } = ts.transpileModule(readFileSync(new URL(path, import.meta.url), "utf8"), {
      compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022, jsx: ts.JsxEmit.ReactJSX },
    })
    const exports = {}
    vm.runInNewContext(outputText, {
      exports, URL, Response,
      require(name) {
        if (name === "@/lib/client-secrets/store.mjs") return { ...store, readMspApp: refuse }
        if (name === "@/lib/sign-in-return") return returns
        if (name === "@/lib/auth-origin") return { withForwardedOrigin: r => r }
        if (name === "@/lib/auth") return { handlers: { GET: refuse, POST: refuse } }
        if (name === "@/lib/msp-trial") return { trialCallback: async () => null }
        if (name === "@/lib/customer-auth") return { clearOtherSession: (_r, res) => res, endRefusedStaffSession: (_r, res) => res }
        if (name === "react/jsx-runtime") return { jsx: (_type, props) => props }
        if (["next/navigation", "@/components/LoginView", "@/lib/datetime", "@/lib/login-errors"].includes(name)) return {}
        throw new Error(name)
      },
    })
    return exports
  }
  const page = load("../app/(admin)/msp/login/page.tsx")
  const view = await page.default({ searchParams: Promise.resolve({}) })
  assert.equal(view.disabled, true)
  assert.match(view.errorMessage, /not confirmed in time.*previous app.*client-secrets.sh over SSH/)
  assert.doesNotMatch(view.errorMessage, /private detail/)
  const route = load("../app/api/auth/[...nextauth]/route.ts")
  const request = (path, headers) => {
    const url = new URL("/api/auth/" + path, "https://console.example.test")
    return { nextUrl: url, url: url.href, headers: new Headers(headers) }
  }
  const session = await route.GET(request("session"))
  assert.equal(await session.json(), null)
  assert.equal(session.headers.get("cache-control"), "no-store")
  const callback = await route.GET(request("callback/azure-ad?code=synthetic"))
  assert.equal(callback.status, 303)
  assert.equal(callback.headers.get("location"), "https://console.example.test/msp/login")
  const start = await route.POST(request("signin/azure-ad", { "X-Auth-Return-Redirect": "1" }))
  assert.deepEqual(await start.json(), { url: "https://console.example.test/msp/login" })
})
