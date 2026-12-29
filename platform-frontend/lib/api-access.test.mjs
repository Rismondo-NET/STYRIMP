import assert from "node:assert/strict"
import { randomBytes, randomUUID } from "node:crypto"
import { readFileSync } from "node:fs"
import test from "node:test"
import { credentialPermissions, customerLabels, hasCustomerAccess, matchingCustomers, permissionLabels } from "./api-access.ts"
import { proxyIntegration, proxyCertificate } from "./certificate-proxy.ts"

const api = "http://127.0.0.1:5000"
const root = "/api/v1/integration"
const customers = root + "/customers"
const customer = customers + "/" + randomUUID()
const token = prefix => "Bearer " + prefix + "_" + randomUUID() + "." + randomBytes(32).toString("base64url")
const auth = token("styapi")
const request = (path, method = "GET", authorization = auth, peer = "test") =>
  new Request("https://console.example.test" + path, { method, headers: {
    authorization, cookie: "session=ignored", "x-console-peer": peer, "x-forwarded-host": "unused.example.test",
  } })

test("integration allows only eight GET resources and forwards only the bearer and validated pagination", async () => {
  const calls = []
  const send = async (url, options) => {
    calls.push({ url, options })
    return Response.json({}, { headers: { "Set-Cookie": "ignored", "Retry-After": "42" } })
  }
  for (const path of [root, root + "/platform", customers + "?limit=200", ...["devices", "subscriptions", "requests", "billing-estimate", "activity"]
    .map(name => customer + "/" + name + "?limit=1&cursor=" + randomUUID())]) {
    const authorization = path === root ? token("stycert") : auth
    const response = await proxyIntegration(request(path, "GET", authorization), api, send)
    assert.equal(response.status, 200)
    assert.equal(response.headers.get("set-cookie"), null)
    assert.equal(response.headers.get("retry-after"), "42")
    assert.equal(response.headers.get("cache-control"), "no-store")
    const { url, options } = calls.at(-1)
    assert.equal(url, api + path)
    assert.equal(options.method, "GET")
    assert.equal(options.cache, "no-store")
    assert.equal(options.redirect, "error")
    assert.equal(options.credentials, "omit")
    assert.equal(options.body, undefined)
    assert.deepEqual(Object.fromEntries(options.headers), { authorization })
  }
  for (const path of ["/api/v1/admin/certificate", "/api/v1/platform-certificate", root + "/unknown", customer,
    customers + "/bad/devices", customer + "/devices/move", customer + "/devices%2Fmove", customer + "/activity/"])
    assert.equal((await proxyIntegration(request(path), api, send)).status, 404)
  for (const method of ["POST", "PUT", "DELETE", "PATCH", "HEAD"])
    assert.equal((await proxyIntegration(request(customers, method), api, send)).status, 404)
  for (const path of [root + "?limit=1", root + "/platform?cursor=" + randomUUID(), ...[
    "limit=0", "limit=-1", "limit=201", "limit=1.5", "limit=1&limit=2", "cursor=", "cursor=bad",
    "cursor=" + randomUUID() + "&cursor=" + randomUUID(), "token=x", "customerId=" + randomUUID(), "limit=1%26bad",
  ].map(query => customers + "?" + query)])
    assert.equal((await proxyIntegration(request(path), api, send)).status, 400)
  for (const value of ["", "Bearer aaa.bbb.ccc", auth.slice(0, -1), auth + "a", auth.replace(/-/g, "0"), auth.replace("styapi", "other")])
    assert.equal((await proxyIntegration(request(root, "GET", value), api, send)).status, 401)
  assert.equal(calls.length, 8)
  const route = readFileSync(new URL("../app/api/v1/integration/[[...resource]]/route.ts", import.meta.url), "utf8")
  assert.doesNotMatch(route, /safeAuth|proxyToPlatformApi|cookie|POST|DELETE/)
})

test("both proxies count credential failures for the same peer", async () => {
  const fail = async () => Response.json({}, { status: 401 })
  for (let i = 0; i < 15; i++) {
    const response = i % 2 === 0
      ? await proxyIntegration(request(root, "GET", auth, "limited"), api, fail)
      : await proxyCertificate(request("/api/v1/platform-certificate", "GET", auth, "limited"), api, fail)
    assert.equal(response.status, 401)
  }
  const limited = await proxyIntegration(request(root, "GET", auth, "limited"), api, fail)
  assert.equal(limited.status, 429)
  assert.ok(limited.headers.get("retry-after"))
  assert.equal((await proxyIntegration(request(root, "GET", auth, "other"), api, fail)).status, 401)
})

test("creation requires explicit permissions and drops hidden selections", () => {
  assert.equal(credentialPermissions([], false, []), null)
  for (const grant of ["customers", "subscriptions", "devices", "requests", "billing", "activity"]) {
    const actions = [grant + ":read"]
    assert.ok(hasCustomerAccess(actions))
    assert.equal(credentialPermissions(actions, true, []), null)
    assert.deepEqual(credentialPermissions(actions, true, ["north"]), { actions, canRead: false, canWrite: false, customerIds: ["north"] })
    assert.equal(credentialPermissions(actions, false, ["north"]).customerIds, null)
  }
  assert.equal(hasCustomerAccess(["platform:read", "read", "write"]), false)
  assert.deepEqual(credentialPermissions(["read", "platform:read", "write"], true, ["north"]),
    { actions: ["platform:read"], canRead: true, canWrite: true, customerIds: null })
})

test("search and readable labels preserve all selections and distinguish unavailable customers", () => {
  const list = [{ id: "north", name: "Example North", tenantId: "1111" }, { id: "south", name: "Example South", tenantId: "2222" }]
  assert.deepEqual(matchingCustomers(list, " NORth "), [list[0]])
  assert.deepEqual(matchingCustomers(list, "west"), [])
  assert.deepEqual(matchingCustomers(list, "2222"), [list[1]])
  const row = credentialPermissions(["devices:read", "write"], true, ["north", "south"])
  assert.deepEqual(permissionLabels(row), ["Read devices", "Replace certificate"])
  assert.equal(customerLabels(row, list), "Example North, Example South")
  assert.equal(customerLabels(row, [list[0]]), "Example North, Deleted customer")
  const twins = list.map(item => ({ ...item, name: "Example" }))
  assert.equal(customerLabels(row, twins), "Example (1111), Example (2222)")
  assert.equal(customerLabels(row, null), "Customer names unavailable")
  assert.equal(customerLabels({ ...row, customerIds: null }, list), "All customers")
  assert.equal(customerLabels({ ...row, actions: [] }, list), null)
})
