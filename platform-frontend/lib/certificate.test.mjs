import assert from "node:assert/strict"
import test from "node:test"
import { randomBytes, randomUUID } from "node:crypto"
import { readFileSync } from "node:fs"
import { proxyCertificate } from "./certificate-proxy.ts"
import { certificateWarning, credentialExpiry, credentialState, deploymentText } from "./certificate.ts"
import { activityHref } from "./activity.ts"

const api = "http://127.0.0.1:5000"
const base = "/api/v1/platform-certificate"
const deployments = base + "/deployments"
const auth = "Bearer stycert_" + randomUUID() + "." + randomBytes(32).toString("base64url")
const request = (path, method, authorization = auth, body) => new Request("https://console.example.test" + path, {
  method, body, headers: { authorization, cookie: "session=private", "x-forwarded-host": "unused.example.test",
    "x-console-peer": "local", "content-type": "application/json", "x-extra": "private" },
})

test("only the three certificate resources pass the bearer, no session or caller headers", async () => {
  const calls = []
  const send = async (url, options) => {
    calls.push([url, options])
    return Response.json({ state: "installing" }, { status: 202, headers: { "set-cookie": "ignore", "retry-after": "5" } })
  }
  for (const [path, method] of [[base, "GET"], [deployments + "/" + randomUUID(), "GET"], [deployments, "POST"]]) {
    const response = await proxyCertificate(request(path, method, auth, method === "POST" ? "{}" : undefined), api, send)
    assert.equal(response.status, 202)
    assert.equal(response.headers.get("set-cookie"), null)
    assert.equal(response.headers.get("cache-control"), "no-store")
    const [url, options] = calls.at(-1)
    assert.equal(url, api + path)
    assert.equal(options.redirect, "error")
    assert.equal(options.credentials, "omit")
    assert.deepEqual(Object.fromEntries(options.headers), method === "GET" ? { authorization: auth } :
      { authorization: auth, "content-type": "application/json" })
  }
  for (const [path, method] of [[base + "/internal", "POST"], [base, "HEAD"], [deployments, "GET"], [base, "POST"], [base, "DELETE"],
    [base + "?token=bad", "GET"], [deployments + "/bad", "GET"], [base + "/extra", "GET"], ["/api/v1/admin/updates", "GET"]])
    assert.equal((await proxyCertificate(request(path, method), api, send)).status, 404)
  for (const authorization of ["", "Bearer session", "Bearer aaa.bbb.ccc"])
    assert.equal((await proxyCertificate(request(base, "GET", authorization), api, send)).status, 401)
  assert.equal((await proxyCertificate(request(deployments, "POST", auth, "x".repeat(1450001)), api, send)).status, 413)
  assert.equal(calls.length, 3)
  const route = readFileSync(new URL("../app/api/v1/platform-certificate/[[...resource]]/route.ts", import.meta.url), "utf8")
  assert.doesNotMatch(route, /safeAuth|proxyToPlatformApi|cookie/)
})

test("failed attempts are limited by the Caddy peer without forwarding its address", async () => {
  const bad = () => proxyCertificate(request(base, "GET", "bad"), api)
  for (let i = 0; i < 16; i++) await bad()
  assert.equal((await bad()).status, 429)
  const second = request(base, "GET", "bad")
  second.headers.set("x-console-peer", "another")
  assert.equal((await proxyCertificate(second, api)).status, 401)
})

test("30-day expiry warning and administrator-only activity destination", () => {
  const at = Date.now()
  const day = n => new Date(at + n * 86400000).toISOString()
  assert.equal(certificateWarning(day(31), at), null)
  assert.match(certificateWarning(day(30), at), /30 days/)
  assert.match(certificateWarning(day(0), at), /expired/)
  for (const role of ["Partner.DeviceOperator", "partner.admin", "Partner.Admin"])
    assert.equal(activityHref({ variant: "admin", roles: [role] }, { destination: "certificate" }),
      role === "Partner.Admin" ? "/admin/settings/certificate" : undefined)
})

test("the latest deployment says when the server has moved to another certificate", () => {
  const text = (served, state, automatic = false) => deploymentText({ automatic,
    certificate: served && { fingerprint: served }, deployment: state && { state, fingerprint: "new" } })
  assert.equal(text("new", "installed"), "Certificate installed")
  assert.match(text("old", "installed"), /no longer in use.*another certificate/)
  assert.match(text("old", "installed", true), /internal certificate/)
  assert.equal(text(null, "installed"), "Certificate installed")
  assert.match(text("old", "restored"), /^Previous certificate restored/)
  assert.match(text("old", null), /^No certificate/)
})

test("API credentials need no expiry and end when they are revoked or expired", () => {
  const now = Date.parse("2026-12-28T10:00:00Z")
  assert.equal(credentialExpiry(0, now), null)
  assert.equal(credentialExpiry(30, now), "2027-01-27T10:00:00.000Z")
  assert.equal(credentialState({ revokedAt: null, expiresAt: null }, now), "active")
  assert.equal(credentialState({ revokedAt: null, expiresAt: "2026-12-28T10:00:00Z" }, now), "expired")
  assert.equal(credentialState({ revokedAt: "2026-12-27T10:00:00Z", expiresAt: null }, now), "revoked")
})

test("an internal deployment remains current across renewals but not after another external switch", () => {
  const latest = { internalDeployment: true, automatic: true,
    certificate: { fingerprint: "renewal" }, deployment: { state: "installed", fingerprint: "first" } }
  assert.match(deploymentText(latest), /renews it automatically/)
  assert.match(deploymentText({ ...latest, automatic: false }), /no longer in use/)
  assert.match(deploymentText({ ...latest, certificate: null }), /could not be checked/)
})
