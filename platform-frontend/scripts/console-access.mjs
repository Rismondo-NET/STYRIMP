// Regression tests against the built console (npm run build) and a fake local API. No external service is called.
import assert from "node:assert/strict"
import { spawn } from "node:child_process"
import { createHmac, generateKeyPairSync, sign } from "node:crypto"
import { once } from "node:events"
import { readdirSync, readFileSync } from "node:fs"
import http from "node:http"
import test, { after, before } from "node:test"
import { encode } from "next-auth/jwt"
import { visibleAreas } from "../lib/activity.ts"
import { buildCommands, buildLinks, buildNavigation } from "../lib/navigation.ts"
import { buildAttention } from "../lib/overview-attention.ts"
import { sourceLink } from "../lib/source.ts"
import { checkReportTitle } from "./check-report-title.mjs"

let webPort, apiPort, web
const tenant = "00000000-0000-4000-8000-000000000001", customer = "00000000-0000-4000-8000-0000000000aa"
const person = "00000000-0000-4000-8000-0000000000bb"
const secret = crypto.randomUUID()
const fixtureApp = { clientId: crypto.randomUUID(), clientSecret: crypto.randomUUID() }
const accessToken = roles => `x.${Buffer.from(JSON.stringify({ tid: tenant, oid: person, acct: "0", roles })).toString("base64url")}.x`
const calls = []
let state, api, next

const views = {
  autopilot: ["Customer.Viewer", "Customer.DeviceOperator", "Customer.Admin"], licenses: ["Customer.Viewer", "Customer.LicenseManager", "Customer.Admin"],
  "azure-costs": ["Customer.BillingReader", "Customer.Admin"],
  azure: ["Customer.Viewer", "Customer.LicenseManager", "Customer.Admin"], costs: ["Customer.BillingReader", "Customer.Admin"], prices: ["Customer.Viewer", "Customer.LicenseManager", "Customer.Admin"],
}
const opens = key => state.modules.includes(key) && state.roles.some(role => views[key].includes(role))

function answer(request, response) {
  const url = new URL(request.url, "http://api")
  calls.push(`${request.method} ${request.url}`)
  if (state.hold) return state.hold(request, response)
  const send = (status, body) => { response.writeHead(status, { "content-type": "application/json" }); response.end(JSON.stringify(body)) }
  if (state.report && state.report(url, send)) return
  if (url.pathname === "/health/ready") return send(200, { status: "ready", checks: { postgres: "ok", storage: "ok" } })
  if (url.pathname === "/organizations/oauth2/v2.0/token") return state.refreshError ? send(401, state.refreshError) : send(200, state.exchange)
  if (url.pathname === "/common/discovery/v2.0/keys") return send(200, { keys: [state.key] })
  if (url.pathname.endsWith("/oauth2/v2.0/token")) return state.refreshError ? send(400, state.refreshError) : send(200, { access_token: `x.${Buffer.from(JSON.stringify(state.claims)).toString("base64url")}.x`, expires_in: 3600 })
  if (url.pathname === "/api/v1/customer-sign-in") return send(state.signInStatus ?? 200, { status: state.access, code: state.signInCode, reason: state.reason })
  if (url.pathname === "/api/me" && state.nonJson) return response.end("unavailable")
  if (url.pathname === "/api/me" && state.meStatus) return send(state.meStatus, {})
  if (url.pathname === "/api/auth/sync-login") state.callback = request.headers["x-styrimp-staff-callback"]
  if (url.pathname === "/api/auth/sync-login" && state.syncReady) return send(200, { userId: "u" })
  if (state.refusal) return send(403, { message: state.refusal })
  if (url.pathname === "/api/me") return send(200, { userId: "u", customerId: state.partner ? null : customer, oid: person, homeTenantId: tenant, displayName: "Test", email: null, roles: state.roles, mayRequestChanges: Boolean(state.changes),
    customer: state.partner ? null : { id: customer, name: "Fictional", tenantId: tenant, status: "active", licensesSyncEnabled: false, licensesCommerceMode: "approval_required" } })
  if (url.pathname === "/api/v1/admin/customers/selection") {
    const id = url.searchParams.get("customerId")
    return send(200, { hasCustomers: true, customer: id && id !== customer ? null : {
      id: customer, name: "Fictional", tenantId: tenant, status: "active", allowedModules: [], licensesCommerceMode: "approval_required",
    } })
  }
  if (url.pathname === "/api/v1/admin/customers/overview") return send(200, { groups: [], active: 0, registered: null, failures: [] })
  if (url.pathname === "/api/v1/admin/customers/picker") {
    response.setHeader("Cache-Control", "no-store")
    return send(200, { items: [], total: 0, counts: { all: 0 }, nextCursor: null })
  }
  if (url.pathname === `/api/v1/admin/billing/customers/${customer}`) return send(503, {})
  if (url.pathname === "/api/v1/admin/billing/lists") return send(200, { uploads: [], countries: [], month: "2026-01" })
  if (url.pathname === "/api/v1/admin/client-secrets") return send(200, { credentials: [], rotationEnabled: false, revision: "test" })
  if (state.partner && request.method === "GET" && /^\/api\/v1\/admin\/(updates|notifications|certificate|general|backups|connection-status|security-checks|billing\/settings)$/.test(url.pathname))
    return send(503, {})
  if (state.moduleReadFailed && url.pathname === `/api/v1/customers/${customer}/modules`) return send(503, {})
  if (url.pathname.endsWith("/modules")) return send(200, [...Object.keys(views).map(key => ({ key, enabled: opens(key), summary: {} })),
    ...(state.changes ? [{ key: "change-requests", enabled: true, summary: {} }] : [])])
  if (state.noSubscription && url.searchParams.has("subscriptionId")) return send(404, { message: "This subscription has no usage in this month." })
  if (url.pathname.endsWith("/azure/costs")) return state.partner || opens("azure-costs")
    ? send(200, { month: null }) : send(403, { message: "This module is not enabled for your customer." })
  for (const [part, key] of [["/licenses/", "licenses"], ["/azure/", "azure"], ["/billing/", "costs"], ["/devices/", "autopilot"]])
    if (url.pathname.includes("/customers/") && url.pathname.includes(part) && !state.partner && !opens(key)) return send(403, { message: "This module is not enabled for your customer." })
  if (url.pathname.endsWith("/devices/overview")) return send(200, { items: [], totalCount: 0, syncedAt: new Date().toISOString() })
  if (url.pathname.endsWith("/devices/autopilot/devices")) return send(200, { items: [], totalCount: 0, hasMore: false, nextCursor: null })
  if (url.pathname.endsWith("/billing/estimate")) return send(200, { asOf: new Date().toISOString(), listMonth: null, subscriptions: [], totals: [], renewals: [], currency: "EUR" })
  if (url.pathname.endsWith("/capabilities")) return send(200, { canManageActions: true, commerceMode: "approval_required" })
  if (url.pathname.endsWith("/azure/subscriptions")) return send(200, { inventoryReadAt: null, inventoryStale: false, plans: null })
  if (url.pathname.endsWith("/attention")) return send(200, { readAt: new Date().toISOString(), updateVersion: null, customers: [] })
  if (url.pathname.endsWith("/silenced")) return send(200, [])
  return send(200, [])
}

async function sessionCookie(options = {}) {
  const secure = options.headers?.["x-forwarded-proto"] === "https"
  const staff = state.partner || options.staff
  const salt = staff ? (secure ? "__Secure-authjs.session-token" : "authjs.session-token") : (secure ? "__Host-customer.session" : "customer.session")
  const key = staff ? secret : createHmac("sha256", secret).update("customer:" + fixtureApp.clientId).digest("base64url")
  const cookie = await encode({ salt, secret: key, token: {
    name: "Test", rawClaims: options.rawClaims, oid: person, tid: tenant, roles: state.roles, accessToken: options.accessToken ?? accessToken(state.roles),
    refreshToken: "local", accessTokenExpiresAt: options.expired ? 1 : Date.now() + 3_600_000 } })
  return { name: salt, value: cookie }
}

async function get(path, options = {}) {
  const { name: salt, value: cookie } = await sessionCookie(options)
  // http.request keeps the path exactly as written; fetch would normalise it first.
  return new Promise((resolve, reject) => {
    const request = http.request({ host: "127.0.0.1", port: webPort, path, method: options.method ?? "GET", signal: options.signal,
      headers: { cookie: `${salt}=${cookie}`, "x-forwarded-proto": "http", ...options.headers } }, response => {
      let body = ""
      response.on("data", chunk => body += chunk).on("end", () => resolve({ status: response.statusCode, location: response.headers.location, cache: response.headers["cache-control"], body }))
    })
    request.on("error", reject).end(options.body)
  })
}

// The console may only reach this machine. The Entra token endpoint is answered by the fake API.
const preload = () => `const real = globalThis.fetch; globalThis.fetch = (input, init) => { const url = new URL(input.url ?? input);
  if (url.hostname === "login.microsoftonline.com") return real("http://127.0.0.1:${apiPort}" + url.pathname, init);
  if (url.hostname !== "127.0.0.1") throw new Error("blocked " + url.hostname); return real(input, init) }`

before(async () => {
  api = http.createServer(answer).listen(0, "127.0.0.1")
  await once(api, "listening")
  apiPort = api.address().port
  const reservation = http.createServer().listen(0, "127.0.0.1")
  await once(reservation, "listening")
  webPort = reservation.address().port
  web = `http://127.0.0.1:${webPort}`
  reservation.close()
  await once(reservation, "close")
  await startConsole({ CUSTOMER_PORTAL_CLIENT_ID: fixtureApp.clientId, CUSTOMER_PORTAL_CLIENT_SECRET: fixtureApp.clientSecret })
})

async function startConsole(extra = {}) {
  next = spawn(process.execPath, ["--import", `data:text/javascript,${encodeURIComponent(preload())}`, "node_modules/next/dist/bin/next", "start", "-H", "127.0.0.1", "-p", String(webPort)], { stdio: "ignore", env: {
    PATH: process.env.PATH, PORT: String(webPort), NEXT_TELEMETRY_DISABLED: "1", PLATFORM_API_URL: `http://127.0.0.1:${apiPort}`, AUTH_SECRET: secret,
    AZURE_AD_TENANT_ID: tenant, AZURE_AD_CLIENT_ID: "00000000-0000-4000-8000-000000000002", AZURE_AD_CLIENT_SECRET: "placeholder", ...extra } })
  for (let i = 0; i < 300; i++) {
    if (next.exitCode !== null) throw new Error("Next exited before startup. Run npm run build first.")
    if (await fetch(web + "/login").then(r => r.ok, () => false)) return
    await new Promise(done => setTimeout(done, 100))
  }
  throw new Error("The console did not start.")
}
after(async () => {
  api?.close()
  api?.closeAllConnections()
  if (next && next.exitCode === null && next.signalCode === null) {
    const exited = once(next, "exit")
    next.kill()
    await exited
  }
})

test("customer report title follows the built console through navigation and Back", async () => {
  state = { partner: true, roles: ["Partner.Admin"], modules: [] }
  await checkReportTitle(web, customer, tenant, await sessionCookie(), state)
})

for (const [method, ends] of [["GET", true], ["POST", false]]) test(`a browser that gives up a ${method} ${ends ? "also ends" : "does not end"} it in the API`, async () => {
  let ended = false, arrived
  const arrival = new Promise(done => arrived = done)
  state = { partner: true, roles: ["Partner.Admin"], modules: [], hold: (_, response) => { response.on("close", () => ended = true); arrived(response) } }
  const abort = new AbortController()
  const reply = get("/api/v1/admin/customers", { method, signal: abort.signal, headers: { origin: web, "sec-fetch-site": "same-origin" } }).catch(error => error.name)
  const held = await arrival
  abort.abort()
  assert.equal(await reply, "AbortError")
  for (let i = 0; i < (ends ? 100 : 15) && !ended; i++) await new Promise(done => setTimeout(done, 100))
  assert.equal(ended, ends)
  held.end("{}")
})

const pages = ["/dashboard", "/azure", "/licenses", "/orders", "/activity", "/billing", "/devices/autopilot/devices"]
for (const path of pages) test(`a suspended customer that opens ${path} reads why access ended`, async () => {
  state = { roles: ["Customer.Admin"], modules: Object.keys(views), refusal: "Your organisation is suspended." }
  const page = await get(path)
  assert.match(`${page.status} ${page.location}`, /^307 \/customer-access/, `${path}: HTTP ${page.status}`)
})

test("the former guest bookmark redirects to the read-only list", async () => {
  state = { partner: true, roles: ["Partner.Admin"], modules: [] }
  const base = "/msp/settings/customer-sign-in/"
  assert.equal((await get(base + "guests?customerId=" + customer)).location, base + "former-guests?customerId=" + customer)
})

const adminPages = ["overview", "orders", "change-requests", "licenses", "activity", "customers", "customers/partner-center", "customers/access-requests", "settings", "customer", "billing", "azure", "devices/autopilot", ...["api", "backups", "certificate", "client-secrets", "connection-status", "customer-sign-in", "flytimp", "general", "notifications", "price-lists", "pricing", "region", "security-checks", "updates"].map(page => "settings/" + page)]
for (const path of adminPages) test(`a partner whose role was removed opens /msp/${path} without a server error`, async () => {
  state = { partner: true, roles: ["Partner.Admin"], modules: [], refusal: "No application role is assigned to your account." }
  const page = await get(`/msp/${path}`)
  assert.equal(page.status, 307)
  assert.equal(page.location, "/signed-in")
})

for (const path of ["/api/v1/admin/billing/markup", "/api/v1/admin/Billing/markup", "/api/v1/admin/updates/check", "/api/v1/admin/Updates/check",
  `/api/v1/admin/customers/${customer}/reactivate`, `/api/v1/admin/Customers/${customer}/reactivate`, "/api/v1/admin/certificate/Credentials"])
  test(`a cross-origin POST to ${path} is refused by the console`, async () => {
    state = { partner: true, roles: ["Partner.Admin"], modules: [] }
    calls.length = 0
    const reply = await get(path, { method: "POST", headers: { origin: "https://other.example", "sec-fetch-site": "same-site", "content-type": "text/plain" }, body: "{}" })
    assert.deepEqual({ status: reply.status, forwarded: calls }, { status: 403, forwarded: [] })
  })

for (const path of ["/api/v1/..%2F..%2Fhealth%2Fready", "/api/v1/%2e%2e%2f%2e%2e%2fhealth/ready", "/api/v1/x%3Fa=b/y"])
  test(`the catch-all keeps ${path} below /api/v1`, async () => {
    state = { roles: ["Customer.Viewer"], modules: [] }
    calls.length = 0
    const reply = await get(path)
    assert.ok(calls.every(call => call.startsWith("GET /api/v1/") && !call.includes("?")), `HTTP ${reply.status} ${reply.body}; forwarded: ${calls}`)
  })

test("existing staff cookies and refreshes cannot replace a fresh sign-in", async () => {
  const roles = ["Partner.Admin"]
  state = { partner: true, roles, claims: { roles, tid: tenant, oid: person, acct: "0" }, modules: [], syncReady: true }
  for (const expired of [false, true]) {
    calls.length = 0
    const response = await get("/signed-in", { expired, headers: { "x-styrimp-staff-callback": "1" } })
    assert.equal(response.location, "/dashboard")
    assert.ok(calls.includes("POST /api/auth/sync-login"))
    assert.equal(state.callback, undefined)
  }
  for (const acct of [undefined, "1", "unknown", ["0", "0"]]) {
    const payload = Buffer.from(JSON.stringify({ tid: tenant, oid: person, roles, acct })).toString("base64url")
    calls.length = 0
    const response = await get("/msp/overview", { accessToken: "x." + payload + ".x" })
    assert.match(response.location, /^\/msp\/login/)
    assert.equal(calls.length, 0)
  }
})

for (const claims of [{ roles: ["Customer.Viewer"] }, {}, { tid: tenant, oid: person, roles: ["Partner.Admin"] },
  { tid: tenant, oid: person, roles: ["Partner.Admin"], acct: "1" }, { tid: tenant, roles: ["Partner.Admin"], acct: "0" },
  { tid: tenant, oid: "00000000-0000-4000-8000-0000000000cc", roles: ["Partner.Admin"], acct: "0" }])
  test(`a refreshed staff token with ${JSON.stringify(claims)} ends the session`, async () => {
    state = { partner: true, roles: ["Partner.Admin"], modules: [], claims }
    assert.equal(JSON.parse((await get("/api/auth/session", { expired: true })).body), null)
  })

test("signed-out bookmarks use the right entry point and return only after access checks", async () => {
  const anonymous = path => get(path, { headers: { cookie: "", "x-styrimp-page": "/orders?requestId=wrong" } })
  state = { partner: true, roles: ["Partner.Admin"], modules: [], syncReady: true }
  const bookmark = "/msp/settings/general?customerId=a%26b"
  const legacy = await anonymous("/admin/settings/general?customerId=a%26b")
  assert.equal(legacy.location, bookmark)
  for (const path of [bookmark, ...adminPages.map(name => "/msp/" + name), "/msp/settings/customer-sign-in/recovery", "/msp/settings/customer-sign-in/former-guests"]) {
    const entry = await anonymous(path)
    assert.equal(entry.location, "/msp/login?" + new URLSearchParams({ returnTo: path }), path)
  }
  assert.equal((await anonymous("/msp/settings?code=private")).location, "/msp/login")
  assert.match((await anonymous("/msp/login")).body, /Partner staff sign-in/)
  const staff = "/signed-in?" + new URLSearchParams({ staff: "1", returnTo: bookmark })
  const oldReturn = "/signed-in?" + new URLSearchParams({ returnTo: "/orders?requestId=one" })
  assert.equal((await get(staff)).location, bookmark)
  assert.equal((await get(oldReturn)).location, "/dashboard")
  state = { roles: ["Customer.Viewer"], modules: [], syncReady: true }
  assert.equal((await anonymous("/orders?requestId=one")).location, "/login?returnTo=%2Forders%3FrequestId%3Done")
  assert.equal((await get(oldReturn)).location, "/dashboard")
  assert.equal((await get(staff)).location, "/dashboard")
  state.syncReady = false
  state.refusal = "Your organisation is suspended."
  assert.equal((await get("/dashboard")).location, "/customer-access")
})

test("failed Microsoft callbacks return to the initiating login page", async () => {
  state = { roles: [], modules: [] }
  for (const [callback, login] of [["/signed-in?staff=1", "/msp/login"], ["/signed-in", "/msp/login"]]) {
    const response = await get("/api/auth/callback/azure-ad?error=access_denied", { headers: {
      cookie: "authjs.callback-url=" + encodeURIComponent("http://console.example.test" + callback), "x-forwarded-host": "console.example.test",
    } })
    const target = new URL(response.location)
    assert.equal(target.pathname, login)
    assert.ok(target.searchParams.has("error"))
    assert.match((await get(target.pathname + target.search, { headers: { cookie: "" } })).body, /login-error/)
  }
})

test("old /admin page addresses forward to /msp for GET and HEAD only", async () => {
  state = { partner: true, roles: ["Partner.Admin"], modules: [] }
  for (const method of ["GET", "HEAD"]) {
    const reply = await get("/admin/orders?customerId=a%26b", { method })
    assert.deepEqual({ status: reply.status, location: reply.location }, { status: 307, location: "/msp/orders?customerId=a%26b" })
  }
  // Next.js may first collapse the double slash; either way the answer is a path on this host.
  for (const path of ["/admin//evil.example", "//evil.example"]) assert.match((await get(path)).location ?? "/msp/", /^\/(?!\/)/)
  assert.notEqual((await get("/admin/orders", { method: "POST", body: "x" })).status, 307)
  assert.equal((await get("/admin")).location, "/msp")
  assert.equal((await get("/msp")).location, "/msp/overview")
  assert.equal((await get("/msp?customerId=a%26b")).location, "/msp/overview?customerId=a%26b")
  assert.notEqual((await get("/administrator")).location?.startsWith("/msp"), true)
})

test("a customer who opens /msp is sent away like before", async () => {
  state = { roles: ["Customer.Viewer"], modules: [] }
  assert.equal((await get("/msp/overview")).location, "/dashboard")
})

test("old Azure costs links keep customer and month in Billing", async () => {
  for (const partner of [false, true]) {
    const base = partner ? "/msp" : ""
    state = { partner, roles: [partner ? "Partner.Admin" : "Customer.BillingReader"], modules: ["azure-costs"] }
    const query = `&customerId=${customer}&month=2026-11`
    assert.equal((await get(base + "/azure?tab=costs" + query)).location, base + "/billing?tab=azure" + query)
  }
})

test("a failed module form keeps links from the separate permitted module manifest", async () => {
  state = { roles: ["Customer.Admin"], modules: ["licenses", "azure"], moduleReadFailed: true }
  const { body } = await get("/settings/modules")
  assert.match(body, /Try again/)
  assert.match(body, /href="\/licenses"/)
  assert.match(body, /href="\/azure"/)
  assert.doesNotMatch(body, /href="\/billing"/)
})

test("billing explains the role limit before the module setting", async () => {
  state = { roles: ["Customer.Viewer"], modules: ["costs"] }
  assert.match((await get("/billing")).body, /Your role does not include this area/)
})

test("billing loads only the selected permitted report", async () => {
  for (const modules of [["costs"], ["azure-costs"], ["costs", "azure-costs"]]) {
    state = { roles: ["Customer.BillingReader"], modules }
    calls.length = 0
    const reply = await get("/billing?tab=azure&month=2026-11&subscriptionId=sample")
    const azure = opens("azure-costs")
    assert.equal(calls.some(path => path.endsWith("/azure/costs?month=2026-11&subscriptionId=sample")), azure)
    assert.equal(calls.some(path => path.endsWith("/billing/estimate")), !azure)
    assert.equal(reply.body.includes('aria-label="Billing"'), modules.length === 2)
  }
})

test("a month without the selected subscription explains itself and keeps the month", async () => {
  state = { roles: ["Customer.BillingReader"], modules: ["costs", "azure-costs"], noSubscription: true }
  const { body } = await get("/billing?tab=azure&month=2026-10&subscriptionId=sample")
  assert.match(body, /This subscription has no usage in this month/)
  assert.match(body, /href="\?tab=azure&amp;month=2026-10"[^>]*>Show all subscriptions/)
  assert.match(body, /href="\?tab=azure"[^>]*>Show the latest month/)
  assert.match(body, /href="\?month=2026-10&amp;subscriptionId=sample&amp;tab=licenses"/)
})

test("a customer with Azure but without Licenses finds its requests on Orders", async () => {
  state = { roles: ["Customer.Admin"], modules: ["azure"] }
  calls.length = 0
  const page = await get("/orders")
  assert.equal(page.status, 200)
  // The browser reads the list. The page only has to ask for the Azure one.
  assert.match(page.body, /\\"audience\\":\\"customer\\"[^}]*\\"azure\\":true/)
  assert.ok(!calls.some(call => call.includes("/actions")))
})
test("a billing reader that opens /activity reads that the role does not include it", async () => {
  state = { roles: ["Customer.BillingReader"], modules: ["costs"] }
  assert.match((await get("/activity")).body, /does not include this area/)
})
test("the menu does not offer Activity when no area is left to read", () => {
  const input = { variant: "customer", roles: ["Customer.Viewer"], licensesEnabled: false, azureEnabled: false, autopilotEnabled: false, billingEnabled: false }
  assert.deepEqual(visibleAreas(input), [])
  assert.ok(!buildCommands(input).some(command => command.href === "/activity"))
  assert.ok(!buildNavigation(input).flatMap(group => group.items).some(item => item.key === "activity"))
})
test("an alert for a partner device operator links to a page that role can open", async () => {
  state = { partner: true, roles: ["Partner.DeviceOperator"], modules: [] }
  const links = buildLinks({ variant: "admin", roles: state.roles, customerId: customer })
  const [alert] = buildAttention({ status: "suspended", licenses: null, devices: null }, links, false)
  assert.equal(alert.href, links.overview)
  assert.equal(alert.action, "Open Overview")
  const page = await get(alert.href)
  assert.equal(page.status, 200, `"${alert.action}" ${alert.href}: HTTP ${page.status} ${page.location}`)
})

test("access refusal ends on the sign-in explanation, even when sync succeeds but /api/me still refuses", async () => {
  state = { partner: true, roles: ["Partner.Admin"], modules: [], refusal: "Your organisation is suspended." }
  assert.match((await get("/signed-in")).body, /Your organisation is suspended/)
  state.syncReady = true
  const result = await get("/signed-in")
  assert.equal(result.status, 200)
  assert.match(result.body, /Sign-in not finished/)
})

test("a service failure is not an access refusal", async () => {
  state = { roles: ["Customer.Viewer"], modules: [], meStatus: 503 }
  assert.equal((await get("/dashboard")).location, "/customer-access?error=check")
})

test("an ID token cannot restore missing access roles", async () => {
  state = { roles: [], modules: [] }
  assert.equal((await get("/dashboard", { staff: true, rawClaims: { roles: ["Partner.Admin"] } })).location, "/login")
})

test("role removal on refresh ends the staff session", async () => {
  state = { partner: true, roles: ["Partner.Admin"], modules: [], claims: {} }
  assert.equal((await get("/dashboard", { expired: true })).location, "/login")
})

test("a temporary refresh failure keeps the session and offers a retry", async () => {
  state = { partner: true, roles: ["Partner.Admin"], modules: [], refreshError: { error: "temporarily_unavailable" }, meStatus: 401 }
  assert.equal(JSON.parse((await get("/api/auth/session", { expired: true })).body).error, "RefreshAccessTokenError")
  assert.equal((await get("/dashboard", { expired: true })).location, "/signed-in")
  const page = await get("/signed-in", { expired: true })
  assert.equal(page.status, 200)
  assert.match(page.body, /Sign-in not finished/)
  assert.equal((await get("/login", { expired: true })).status, 200)
})

for (const error of ["invalid_grant", "interaction_required"]) test(`a refresh refused with ${error} ends the session without a loop`, async () => {
  state = { partner: true, roles: ["Partner.Admin"], modules: [], refreshError: { error } }
  assert.equal(JSON.parse((await get("/api/auth/session", { expired: true })).body), null)
  assert.equal((await get("/dashboard", { expired: true })).location, "/login")
  assert.equal((await get("/signed-in", { expired: true })).location, "/msp/login")
  assert.equal((await get("/login", { expired: true })).status, 200)
  assert.equal((await get("/api/me", { expired: true })).status, 401)
})

test("the sign-in page explains an API failure after a successful sync", async () => {
  state = { partner: true, roles: ["Partner.Admin"], modules: [], syncReady: true, meStatus: 503 }
  const page = await get("/signed-in")
  assert.equal(page.status, 200)
  assert.match(page.body, /Sign-in not finished/)
})

const routeFiles = readdirSync(new URL("../app/api", import.meta.url), { recursive: true }).filter(file => file.endsWith("route.ts") && /\[[a-z]/i.test(file) && !/\[\[?\.\.\./.test(file))
test("no route parameter can change the path that reaches the API", async () => {
  state = { partner: true, roles: ["Partner.Admin"], modules: Object.keys(views) }
  assert.ok(routeFiles.length > 15)
  for (const file of routeFiles) {
    const source = readFileSync(new URL("../app/api/" + file, import.meta.url), "utf8")
    const methods = [...source.matchAll(/export async function ([A-Z]+)/g)].map(match => match[1])
    const parts = ("/api/" + file.replace(/\/route\.ts$/, "")).split("/")
    for (const [index, part] of parts.entries()) if (part.startsWith("[")) for (const method of methods)
      for (const value of ["..%2F..%2F..%2Fhealth%2Fready", "x%2F..%2F..%2Fbilling%2Fmarkup%3F", "..%5C..%5Cbilling", "%2E%2E%2Fcustomers", "x%252F..%252F..%252Fhealth"]) {
        const path = parts.map((item, at) => at === index ? value : item.startsWith("[") ? customer : item).join("/")
        calls.length = 0
        const reply = await get(path, { method, headers: { origin: web, "content-type": "application/json" }, body: method === "GET" ? undefined : "{}" })
        // A doubly encoded value is data and stays one segment. Everything else is refused.
        if (value.includes("%25") && reply.status === 200) assert.ok(calls.length && calls.every(call => call.includes("/" + value)), `${method} ${path}: ${calls}`)
        else assert.deepEqual([calls, reply.status >= 400], [[], true], `${method} ${path}`)
      }
  }
})

test("only partner administrators see discovery and its list is never cached", async () => {
  const path = "/api/v1/admin/customers/partner-center"
  state = { partner: true, roles: ["Partner.DeviceOperator"], modules: [] }
  calls.length = 0
  assert.equal((await get(path)).status, 403)
  assert.deepEqual(calls, [])
  state.roles = ["Partner.Admin"]
  const reply = await get(path)
  assert.deepEqual([reply.status, reply.cache, calls.length], [200, "no-store", 1])
  assert.match((await get("/msp/customers/partner-center")).body, /Partner Center customers/)
  calls.length = 0
  assert.ok((await get(path, { method: "POST", headers: { origin: web, "sec-fetch-site": "same-origin", "content-type": "application/json" }, body: "{}" })).status >= 400)
  assert.deepEqual(calls, [])
})

test("only partner administrators reach estimate prices, which are never cached", async () => {
  const path = `/api/v1/admin/billing/customers/${customer}/estimate-options?quantity=1`
  state = { partner: true, roles: ["Partner.DeviceOperator"], modules: [] }
  calls.length = 0
  assert.equal((await get(path)).status, 403)
  assert.deepEqual(calls, [])
  state.roles = ["Partner.Admin"]
  const reply = await get(path)
  assert.deepEqual([reply.status, reply.cache, calls.length], [200, "no-store", 1])
})

test("estimate PDFs need a partner administrator, the same origin and a small body", async () => {
  const send = (origin = web, body = "{}") => get(`/api/v1/admin/billing/customers/${customer}/estimate-pdf`,
    { method: "POST", headers: { origin, "content-type": "application/json" }, body })
  state = { partner: true, roles: ["Partner.DeviceOperator"], modules: [] }
  calls.length = 0
  assert.equal((await send()).status, 403)
  state.roles = ["Partner.Admin"]
  assert.equal((await send("https://other.example.test")).status, 403)
  assert.equal((await send(web, " ".repeat(128 * 1024 + 1))).status, 413)
  assert.deepEqual(calls, [])
  const reply = await send()
  assert.deepEqual([reply.status, reply.cache, calls.length], [200, "no-store", 1])
})

test("Microsoft invoices are read and set by partner administrators only, and never cached", async () => {
  const base = "/api/v1/admin/billing/partner-invoices"
  const reads = [base, base + "/sync", base + "/unusual?month=2026-11-01", base + "/INV-1", base + "/INV-1/csv?chargeType=new", base + "/INV-1/reconciliation"]
  const origin = { origin: web, "content-type": "application/json" }
  for (const roles of [["Partner.DeviceOperator"], ["Customer.Admin"], []]) {
    state = { partner: true, roles, modules: [] }
    const expected = roles.includes("Partner.DeviceOperator") ? 403 : 401
    calls.length = 0
    for (const path of reads) assert.equal((await get(path)).status, expected, roles + " " + path)
    assert.equal((await get(base + "/sync", { method: "PUT", headers: origin, body: "{}" })).status, expected)
    assert.equal((await get(base + "/sync/run", { method: "POST", headers: origin, body: "{}" })).status, expected)
    assert.deepEqual(calls, [])
  }
  state = { partner: true, roles: ["Partner.Admin"], modules: [] }
  for (const path of reads) {
    calls.length = 0
    const reply = await get(path)
    assert.deepEqual([reply.status, reply.cache, calls], [200, "no-store", ["GET " + path]], path)
  }
  for (const [method, path] of [["PUT", "/sync"], ["POST", "/sync/run"]]) {
    calls.length = 0
    assert.equal((await get(base + path, { method, headers: { ...origin, origin: "https://other.example.test" }, body: "{}" })).status, 403)
    assert.deepEqual(calls, [])
    const reply = await get(base + path, { method, headers: origin, body: "{}" })
    assert.deepEqual([reply.status, reply.cache, calls], [200, "no-store", [method + " " + base + path]])
  }
  // Nothing else is passed on: no other method, no other path, no odd invoice number.
  calls.length = 0
  for (const [method, path] of [["POST", ""], ["PUT", "/INV-1"], ["POST", "/INV-1"], ["PUT", "/sync/run"], ["POST", "/sync"], ["PUT", "/unusual"], ["DELETE", "/INV-1"]])
    assert.equal((await get(base + path, { method, headers: origin, body: method === "DELETE" ? undefined : "{}" })).status, 405, method + " " + path)
  for (const path of ["/a%20b", "/-x", "/x".repeat(41), "/INV-1/lines", "/sync/run/x", "/INV-1/csv/x"])
    assert.equal((await get(base + path)).status, 404, path)
  assert.deepEqual(calls, [])
})

test("a customer viewer cannot read internal health through a parameter", async () => {
  state = { roles: ["Customer.Viewer"], modules: [] }
  calls.length = 0
  assert.equal((await get("/api/admin/customers/..%2F..%2F..%2Fhealth%2Fready")).status, 403)
  assert.deepEqual(calls, [])
})

for (const host of ["console.example.test", "external.example.test"]) test(`mutations use the public origin at ${host}`, async () => {
  state = { partner: true, roles: ["Partner.Admin"], modules: [] }
  const headers = { origin: "https://" + host, "x-forwarded-host": host, "x-forwarded-proto": "https", "content-type": "application/json" }
  for (const [method, path] of [
    ["PATCH", `/api/admin/customers/${customer}/modules`], ["POST", "/api/admin/customers"],
    ["POST", "/api/v1/admin/billing/markup"], ["POST", "/api/v1/admin/billing/uploads?market=AT"],
    ...["check", "schedule", "prepare", "install", "cancel", "source"].map(action => ["POST", "/api/v1/admin/updates/" + action]),
    ["POST", "/api/v1/admin/certificate/credentials"], ["POST", "/api/v1/admin/customers/verify"],
    ["DELETE", "/api/v1/admin/certificate/credentials/" + customer],
    ["POST", `/api/v1/admin/customers/${customer}/reactivate`], ["POST", `/api/admin/customers/${customer}/suspend`],
    ["POST", "/api/v1/admin/client-secrets/AZURE_AD_CLIENT_SECRET/check"],
    ["POST", "/api/v1/admin/client-secrets/AZURE_AD_CLIENT_SECRET/expiry"],
    ["POST", "/api/v1/admin/client-secrets/PARTNER_CENTER_CLIENT_SECRET/installation"],
    ["POST", "/api/v1/admin/notifications/preview"], ["POST", "/api/v1/admin/general"],
    ["PUT", "/api/v1/admin/client-secrets/AZURE_AD_CLIENT_SECRET"], ["PUT", "/api/v1/attention/silenced"],
    ["DELETE", "/api/v1/attention/silenced"], ["POST", `/api/v1/customers/${customer}/licenses/actions`],
    ["PUT", `/api/v1/customers/${customer}/licenses/favourites`], ["DELETE", `/api/v1/customers/${customer}/licenses/favourites`],
    ["POST", `/api/v1/admin/customers/${customer}/devices/autopilot/uploads`],
  ]) {
    calls.length = 0
    const reply = await get(path, { method, headers, body: method === "DELETE" ? undefined : "{}" })
    assert.equal(reply.status, 200, method + " " + path)
    assert.deepEqual(calls, [method + " " + path])
  }
})

for (const [path, limit] of [["%67eneral", 4096], ["Notifications/test", 32768], ["Updates/check", 4096], ["Billing/markup", 8192],
  ["certificate/Credentials"], [`Customers/${customer}/reactivate`], ["customers/%76erify"], ["Client-secrets"]]) {
  test(`admin checks cover ${path}`, async () => {
    state = { partner: true, roles: ["Partner.DeviceOperator"], modules: [] }
    const options = { method: path === "Client-secrets" ? "GET" : "POST", headers: { origin: web } }
    calls.length = 0
    const route = "/api/v1/admin/" + path
    assert.equal((await get(route, options)).status, 403)
    assert.deepEqual(calls, [])
    if (limit) {
      state.roles = ["Partner.Admin"]
      const reply = await get(route, { ...options, body: "x".repeat(limit + 1) })
      assert.equal(reply.status, path === "Billing/markup" || path === "Updates/check" ? 403 : 413)
      assert.deepEqual(calls, [])
    }
  })
}

test("names, identifiers and query parameters retain their boundaries", async () => {
  state = { roles: ["Customer.Viewer"], modules: [] }
  const path = "/api/v1/customers/" + customer + "/groups/A%20%23%3F%25%C3%A9?cursor=a%2Bb"
  calls.length = 0
  assert.equal((await get(path)).status, 200)
  assert.deepEqual(calls, ["GET " + path])
})

for (const role of ["Partner.DeviceOperator", "Partner.Admin"]) test(`partner pages agree with the menu and search for ${role}`, async () => {
  state = { partner: true, roles: [role], modules: [] }
  const input = { variant: "admin", roles: state.roles }
  const pages = buildNavigation(input).flatMap(group => group.items.map(item => item.href))
  assert.deepEqual(buildCommands(input).filter(item => item.hint === "Page").map(item => item.href), pages)
  for (const path of adminPages) {
    const url = "/msp/" + path
    calls.length = 0
    const reply = await get(url)
    assert.ok(!calls.includes("GET /api/admin/customers"), url)
    assert.ok(!calls.some(call => call.startsWith("GET /api/v1/admin/customers/picker")), url)
    if (path !== "settings/pricing") assert.ok(!calls.includes("GET /api/v1/admin/billing/customers"), url)
    const allowed = pages.includes(url) || (role === "Partner.Admin" && (path === "customer" || path.startsWith("customers/") || path.startsWith("settings/")))
    assert.equal(reply.status, allowed ? 200 : 307, url)
  }
})

test("customer picker responses preserve no-store through the console", async () => {
  state = { partner: true, roles: ["Partner.DeviceOperator"], modules: [] }
  const reply = await get("/api/v1/admin/customers/picker?search=example")
  assert.equal(reply.status, 200)
  assert.equal(reply.cache, "no-store")
})

test("customer pages agree with the menu and search for every role and module combination", async () => {
  const paths = { licenses: "/licenses", azure: "/azure", devices: "/devices/autopilot/devices", orders: "/orders", activity: "/activity", billing: "/billing" }
  for (const role of new Set(Object.values(views).flat())) {
    // Prices changes the catalogue detail only. The other five modules open pages.
    for (let mask = 0; mask < 32; mask++) {
      const modules = ["autopilot", "licenses", "azure", "costs", "azure-costs"].filter((_, i) => mask & (1 << i))
      state = { roles: [role], modules }
      const input = { variant: "customer", roles: state.roles, licensesEnabled: opens("licenses"), azureEnabled: opens("azure"),
        autopilotEnabled: opens("autopilot"), billingEnabled: opens("costs") || opens("azure-costs") }
      const home = await get("/dashboard")
      assert.equal(home.status, 200, `${role} ${modules}`)
      const nav = home.body.match(/<nav[\s\S]*?<\/nav>/g)?.join("") ?? ""
      const commands = buildCommands(input).filter(item => item.hint === "Page")
      await Promise.all(Object.entries(paths).map(async ([key, path]) => {
        const page = await get(path)
        const main = page.body.match(/<main[\s\S]*?<\/main>/)?.[0].replace(/<script[\s\S]*?<\/script>/g, "") ?? ""
        const text = main.replace(/<[^>]+>/g, " ").replace(/\s+/g, " ").trim()
        const context = `${role} [${modules}] ${key}: ${page.status} ${text.slice(0, 170)}`
        const menu = new RegExp(`href="${path}[?"]`).test(nav)
        assert.equal(commands.some(item => item.href === path), menu, context)
        if (key === "orders" && !opens("licenses") && opens("azure")) {
          assert.equal(menu, true, context)
        }
        assert.equal(page.status, 200, context)
        assert.ok(main, context)
        assert.equal(!/not available|not enabled|does not include|Ask your administrator for access/i.test(text), menu, context)
      }))
    }
  }
})

test("every mutation method requires the forwarded origin, including routes with no dedicated checks", async () => {
  state = { roles: ["Partner.Admin"], modules: [], partner: true }
  for (const [method, path] of [
    ["PATCH", `/api/admin/customers/${customer}/modules`],
    ["POST", `/api/v1/customers/${customer}/licenses/actions`],
    ["POST", `/api/v1/admin/customers/${customer}/devices/autopilot/uploads`],
    ["DELETE", `/api/v1/customers/${customer}/licenses/actions/request`],
    ["PUT", "/api/v1/attention/silenced"],
  ]) {
    for (const origin of [undefined, "https://console.example.test"]) {
      calls.length = 0
      const headers = { "x-forwarded-host": "external.example.test", "x-forwarded-proto": "https" }
      if (origin) headers.origin = origin
      assert.equal((await get(path, { method, headers })).status, 403, method + " " + path)
      assert.deepEqual(calls, [])
    }
  }
})

test("sign-in proceeds to the dashboard when sync and the identity check succeed", async () => {
  state = { roles: ["Customer.Viewer"], modules: [], syncReady: true }
  assert.equal((await get("/signed-in")).location, "/dashboard")
})

test("the public source offer is identical without a session and for a suspended customer", async () => {
  state = { roles: ["Customer.Viewer"], modules: [], refusal: "Customer suspended" }
  const version = readFileSync("../VERSION", "utf8").trim()
  const start = calls.length
  const page = await fetch(web + "/legal", { redirect: "manual" })
  assert.equal(page.status, 200)
  const html = await page.text()
  assert.ok(html.includes("AGPL-3.0-only") && html.includes('href="' + sourceLink(version) + '"'))
  assert.ok(html.includes('href="/third-party-licenses.txt"'))
  assert.ok((await (await fetch(web + "/login")).text()).includes('href="/legal"'))
  const suspended = await get("/legal")
  assert.equal(suspended.status, 200)
  assert.equal(suspended.body, html)
  for (const [path, file] of [["/legal/license", "../LICENSE"], ["/legal/notices", "../THIRD-PARTY-NOTICES.md"]]) {
    assert.ok(html.includes('href="' + path + '"'))
    assert.equal(await (await fetch(web + path)).text(), readFileSync(file, "utf8"))
    assert.equal((await get(path)).body, readFileSync(file, "utf8"))
  }
  assert.deepEqual(calls.slice(start), [])
})

test("portal settings stay open with all modules off and only accept same-origin customer admin changes", async () => {
  const path = `/api/v1/customers/${customer}/modules`
  const headers = { origin: web, "content-type": "application/json" }
  const put = { method: "PUT", headers, body: JSON.stringify({ original: [], enabledModules: [] }) }
  state = { roles: ["Customer.Admin"], modules: [] }
  const page = await get("/settings/modules")
  assert.equal(page.status, 200)
  assert.match(page.body, /Save modules/)
  calls.length = 0
  assert.equal((await get(path, { ...put, headers: { ...headers, origin: "https://other.example.test" } })).status, 403)
  assert.deepEqual(calls, [])
  assert.equal((await get(path, put)).status, 200)
  for (const role of ["Partner.Admin", "Customer.Viewer"]) {
    state = { partner: role === "Partner.Admin", roles: [role], modules: [] }
    calls.length = 0
    assert.equal((await get(path)).status, 403)
    assert.equal((await get(path, put)).status, 403)
    assert.deepEqual(calls, state.partner ? [] : ["GET /api/me", "GET /api/me"])
  }
})

test("optional organisation login, portal access withdrawal and console separation", async () => {
  const page = (path, cookie = "") => fetch(web + path, { redirect: "manual", headers: { cookie } })
  const stopped = once(next, "exit")
  next.kill()
  await stopped
  await startConsole()
  const missing = await (await page("/login")).text()
  assert.match(missing, /Customer sign-in is not set up yet/)
  assert.match(missing, /Partner staff/)
  assert.doesNotMatch(missing, /Sign in with your organisation|Guest account|Sign in with Microsoft/)
  for (const path of ["/api/customer-auth/csrf", "/api/customer-auth/callback/customer", "/customer-access"])
    assert.equal((await page(path)).status, 404)
  const exited = once(next, "exit")
  next.kill()
  await exited
  const app = fixtureApp
  await startConsole({ CUSTOMER_PORTAL_CLIENT_ID: app.clientId, CUSTOMER_PORTAL_CLIENT_SECRET: app.clientSecret })
  const login = await (await page("/login")).text()
  for (const text of ["Sign in with your organisation", "Partner staff"]) assert.ok(login.includes(text))
  assert.equal((await page("/api/customer-auth/csrf")).status, 200)
  const portal = (path, cookie = "") => fetch(web + path, { redirect: "manual", headers: {
    cookie, "x-forwarded-host": "portal.example.test", "x-forwarded-proto": "https", "x-styrimp-portal": "customer",
  } })
  assert.match(login, /href="\/msp\/login"/)
  for (const path of ["/msp", "/msp/login", "/msp/settings"]) assert.equal((await portal(path)).status, 404)
  assert.equal((await portal("/signed-in?staff=1")).headers.get("location"), "/login")
  assert.equal((await page("/signed-in?staff=1")).headers.get("location"), "/msp/login")
  const guest = await (await portal("/login")).text()
  assert.doesNotMatch(guest, /Guest account|Sign in with Microsoft/)
  assert.match(guest, /Sign in with your organisation/)
  assert.doesNotMatch(guest, /Partner staff/)
  const csrf = await portal("/api/auth/csrf")
  assert.ok(csrf.headers.getSetCookie().some(line => line.startsWith("__Host-authjs.csrf=")))
  for (const line of csrf.headers.getSetCookie()) assert.doesNotMatch(line, /domain=/i)
  const staffCsrf = await fetch(web + "/api/auth/csrf", { headers: {
    "x-forwarded-host": "admin.example.test", "x-forwarded-proto": "https", "x-styrimp-portal": "admin",
  } })
  assert.ok(staffCsrf.headers.getSetCookie().some(line => line.startsWith("__Host-authjs.csrf=")))
  for (const line of staffCsrf.headers.getSetCookie()) assert.doesNotMatch(line, /domain=/i)
  const salt = "__Host-authjs.session-token"
  const partner = salt + "=" + await encode({ salt, secret, token: {
    roles: ["Partner.Admin"], accessToken: accessToken(["Partner.Admin"]), accessTokenExpiresAt: Date.now() + 3600000,
  } })
  assert.equal((await portal("/signed-in", partner)).headers.get("location"), "/login")
  assert.equal((await portal("/login", partner)).status, 200)
  state = { roles: ["Customer.Viewer"], modules: [], syncReady: true }
  const guestCookie = salt + "=" + await encode({ salt, secret, token: {
    roles: state.roles, accessToken: accessToken(state.roles), accessTokenExpiresAt: Date.now() + 3600000,
  } })
  assert.equal((await portal("/signed-in", guestCookie)).headers.get("location"), "/login")
  assert.equal((await portal("/dashboard", guestCookie)).headers.get("location"), "/login")
  const cancelled = await page("/api/customer-auth/callback/customer?error=access_denied")
  assert.equal(new URL(cancelled.headers.get("location")).pathname, "/customer-access")
  const consent = await page("/api/customer-auth/callback/customer?error=consent_required")
  assert.equal(new URL(consent.headers.get("location")).search, "?error=consent")
  assert.match(await (await page("/customer-access?error=consent")).text(), /Microsoft administrator/)
  assert.match(await (await page("/customer-access?error=account")).text(), /personal Microsoft account/)
  // An administrator who approved the app for an organisation returns without a sign-in.
  const approved = await page("/api/customer-auth/callback/customer?admin_consent=True&tenant=" + crypto.randomUUID())
  assert.equal(new URL(approved.headers.get("location")).pathname, "/login")
  // Follow the real web callback with a locally signed identity and the fake API.
  const jar = new Map([["authjs.session-token.0", "previous"]])
  const cookies = () => [...jar].map(([key, value]) => key + "=" + value).join("; ")
  async function action(path, form) {
    const response = await fetch(web + "/api/customer-auth/" + path, { redirect: "manual",
      headers: { cookie: cookies(), "x-forwarded-host": "portal.example.test", "x-forwarded-proto": "http" }, ...(form && { method: "POST", body: new URLSearchParams(form) }) })
    for (const header of response.headers.getSetCookie()) {
      const [name, value] = header.split(";", 1)[0].split("=")
      if (value) jar.set(name, value)
      else jar.delete(name)
    }
    return response
  }
  const { csrfToken } = await (await action("csrf")).json()
  const start = await action("signin/customer", { csrfToken, callbackUrl: "/orders?requestId=one" })
  const params = new URL(start.headers.get("location")).searchParams
  assert.equal(params.get("redirect_uri"), "http://portal.example.test/api/customer-auth/callback/customer")
  const { publicKey, privateKey } = generateKeyPairSync("rsa", { modulusLength: 2048 })
  const part = value => Buffer.from(JSON.stringify(value)).toString("base64url")
  const identity = { tid: tenant, oid: customer }
  const iat = Math.floor(Date.now() / 1000)
  const issuer = "https://login.microsoftonline.com/" + tenant + "/v2.0"
  const input = part({ alg: "RS256", kid: "local" }) + "." + part({ ...identity, sub: "member", iss: issuer,
    aud: app.clientId, iat, exp: iat + 3600, nonce: params.get("nonce"), email: "member@example.test" })
  state = { roles: ["Customer.Viewer"], modules: [], access: "approved",
    key: { ...publicKey.export({ format: "jwk" }), kid: "local", use: "sig", issuer },
    exchange: { id_token: input + "." + sign("RSA-SHA256", Buffer.from(input), privateKey).toString("base64url"),
      access_token: ("x." + part({ ...identity, roles: ["Partner.Admin"] }) + ".").padEnd(4096, "x"),
      refresh_token: "r".repeat(2048), token_type: "Bearer", expires_in: 3600 } }
  calls.length = 0
  const before = new Map(jar)
  const callback = await action("callback/customer?code=local&state=" + params.get("state"))
  assert.equal(callback.headers.get("location"), "http://portal.example.test/orders?requestId=one")
  assert.equal(calls.filter(path => path === "POST /api/v1/customer-sign-in").length, 1)
  assert.ok(!jar.has("authjs.session-token.0"))
  const cookie = cookies()
  const signedOut = await action("signout", { csrfToken, callbackUrl: "/login" })
  assert.equal(signedOut.headers.get("location"), "http://portal.example.test/login")
  assert.ok(![...jar.keys()].some(name => name.startsWith("customer.session")))
  assert.equal(decodeURIComponent(jar.get("customer.callback")), "http://portal.example.test/login")
  state.partner = true
  state.roles = ["Partner.Admin"]
  state.syncReady = true
  assert.equal((await get("/signed-in?staff=1")).location, "/dashboard")
  state.partner = false
  state.roles = ["Customer.Viewer"]
  const expired = "customer.session=" + await encode({ salt: "customer.session",
    secret: createHmac("sha256", secret).update("customer:" + app.clientId).digest("base64url"),
    token: { accessToken: "x." + part(identity) + ".x", refreshToken: "local", accessTokenExpiresAt: 1 } })
  state.refreshError = { error: "invalid_client" }
  calls.length = 0
  assert.equal((await page("/dashboard", expired)).headers.get("location"), "/login")
  assert.ok(calls.includes("POST /organizations/oauth2/v2.0/token"))
  assert.match(await (await page("/login", expired)).text(), /Sign in with your organisation/)
  state.refreshError = undefined
  assert.ok(cookie.length > 8192 && cookie.length < 12288)
  assert.equal((await page("/dashboard", cookie)).status, 200)
  for (const [status, code, error, text] of [[401, "mfa_required", "mfa", "multifactor authentication"],
    [401, undefined, "denied", "You cannot open the customer portal"], [429, undefined, null, "Sign-in not finished"]]) {
    jar.clear()
    for (const [key, value] of before) jar.set(key, value)
    state.signInStatus = status
    state.signInCode = code
    const failed = await action("callback/customer?code=local&state=" + params.get("state"))
    assert.ok(![...jar.keys()].some(name => name.startsWith("customer.session")))
    const target = new URL(failed.headers.get("location"))
    assert.equal(target.pathname, "/customer-access")
    if (error) assert.equal(target.searchParams.get("error"), error)
    const body = await (await page(target.pathname + target.search, cookie)).text()
    assert.ok(body.includes(text))
    assert.ok(body.includes('href="/login"'))
  }
  state.signInStatus = undefined
  assert.ok((await (await page("/customer-access?error=consent", cookie)).text()).includes('href="/login"'))
  assert.ok((await (await page("/customer-access?error=check", cookie)).text()).includes('href="/dashboard"'))
  assert.equal((await page("/login", cookie)).status, 200)
  for (const name of ["state", "pkce", "nonce"])
    assert.ok(consent.headers.getSetCookie().some(line => line.startsWith("customer." + name + "=;")))
  assert.equal((await page("/msp/overview", cookie)).headers.get("location"), "/dashboard")
  assert.equal((await page("/api/v1/admin/customers", cookie)).status, 403)
  const modules = "/api/v1/customers/" + customer + "/modules"
  assert.equal((await page(modules, cookie)).status, 403)
  state.roles = ["Customer.Admin"]
  assert.equal((await page(modules, cookie)).status, 200)
  for (const status of [401, 403, 502, 429]) {
    state.meStatus = status
    const result = await page(modules, cookie)
    assert.equal(result.status, [401, 403].includes(status) ? status : 503)
    assert.equal(result.headers.get("cache-control"), "no-store")
  }
  state.nonJson = true
  assert.equal((await page(modules, cookie)).status, 503)
  state.nonJson = false
  state.meStatus = 403
  for (const path of ["/dashboard", "/orders", "/activity", "/licenses", "/azure", "/billing", "/settings/modules", "/devices/autopilot/devices"])
    assert.equal((await page(path, cookie)).headers.get("location"), "/customer-access", path)
  for (const [access, message] of [["pending", "Pending approval"], ["refused", "Access refused"], ["approved", "Sign-in not finished"]]) {
    state.access = access
    const response = await page("/customer-access", cookie)
    assert.equal(response.status, 200)
    assert.ok((await response.text()).includes(message))
  }
  state.access = "refused"
  for (const [reason, title] of [["recovery_hold", "Sign-in paused"], ["person_suspended", "Account suspended"],
    ["organisation_suspended", "Organisation suspended"], ["unknown", "Access refused"]]) {
    state.reason = reason
    const html = await (await page("/customer-access", cookie)).text()
    assert.ok(html.includes(title))
    assert.ok(!html.includes("Organisation (tenant ID)"))
  }
  state = { roles: ["Partner.Admin"], partner: true, modules: [] }
  const both = cookie + "; authjs.session-token=" + await encode({ salt: "authjs.session-token", secret,
    token: { roles: state.roles, accessToken: accessToken(["Partner.Admin"]), accessTokenExpiresAt: Date.now() + 3600000 } })
  assert.equal((await page("/api/v1/admin/customers", both)).status, 200)
  assert.equal((await page("/dashboard", both)).headers.get("location"), "/msp/overview")
})

test("Change requests open for a customer person with the module and the right, and say why not otherwise", async () => {
  const text = page => page.body.match(/<main[\s\S]*?<\/main>/)?.[0].replace(/<script[\s\S]*?<\/script>/g, "").replace(/<[^>]+>/g, " ").replace(/\s+/g, " ") ?? ""
  state = { roles: ["Customer.Viewer"], modules: [], changes: true }
  let page = await get("/change-requests")
  assert.equal(page.status, 200)
  assert.match(page.body.match(/<nav[\s\S]*?<\/nav>/g)?.join("") ?? "", /href="\/change-requests"/)
  assert.doesNotMatch(text(page), /not available/)
  state = { roles: ["Customer.Viewer"], modules: [] }
  page = await get("/change-requests")
  assert.equal(page.status, 200)
  assert.doesNotMatch(page.body.match(/<nav[\s\S]*?<\/nav>/g)?.join("") ?? "", /href="\/change-requests"/)
  assert.match(text(page), /Change requests are not available/)
})
