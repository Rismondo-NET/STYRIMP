import test from "node:test"
import assert from "node:assert/strict"
import { createHash, generateKeyPairSync, randomBytes, randomUUID, sign } from "node:crypto"
import { encode, decode } from "@auth/core/jwt"
import { beginTrial, trialCallback } from "./msp-trial.ts"
import { staffSessionKey } from "./client-secrets/store.mjs"

const admin = async () => ({ kind: "partner", user: { roles: ["Partner.Admin"] }, accessToken: "original" })
const origin = "https://staff.example.test"
const auth = origin + "/api/auth/callback/azure-ad"
const start = origin + "/api/msp-app-trial"
const tenant = process.env.AZURE_AD_TENANT_ID = randomUUID()
const issuer = "https://login.microsoftonline.com/" + tenant + "/v2.0"
const app = { clientId: randomUUID(), clientSecret: randomBytes(32).toString("hex") }
const root = process.env.AUTH_SECRET = randomBytes(32).toString("hex")
process.env.PLATFORM_API_URL = "http://api.test"
const { privateKey } = generateKeyPairSync("rsa", { modulusLength: 2048 })
const part = value => Buffer.from(JSON.stringify(value)).toString("base64url")

test("no generation keeps existing sessions, switching and returning each invalidate the preceding cookie", async () => {
  const salt = "__Host-authjs.session-token"
  const first = await encode({ token: { sub: "member" }, salt, secret: root })
  assert.equal((await decode({ token: first, salt, secret: staffSessionKey(app) })).sub, "member")
  const active = { ...app, generation: randomUUID() }
  await assert.rejects(decode({ token: first, salt, secret: staffSessionKey(active) }))
  const token = await encode({ token: { sub: "member" }, salt, secret: staffSessionKey(active) })
  assert.equal(staffSessionKey(active), staffSessionKey({ ...active, clientSecret: "rotated" }))
  await assert.rejects(decode({ token, salt, secret: staffSessionKey({ ...app, generation: randomUUID() }) }))
})

test("cross-site requests, customer hosts, GET and non-admin sessions never start a trial", async () => {
  const headers = { origin, host: new URL(origin).host }
  for (const [method, extra, session] of [["GET", {}, admin], ["POST", { origin: "https://other.example.test" }, admin],
    ["POST", { "x-styrimp-portal": "customer" }, admin], ["POST", {}, async () => null],
    ["POST", {}, async () => ({ ...await admin(), user: { roles: ["Partner.DeviceOperator"] } })]]) {
    assert.equal((await beginTrial(new Request(start, { method, headers: { ...headers, ...extra } }), session)).status, 403)
  }
})

for (const mode of ["shared", "admin"]) for (const outcome of ["ok", "cancel", "missing-refresh", "session-ended"]) {
  test("real Auth.js trial never publishes a session · " + mode + " · " + outcome, async () => {
    const headers = { origin, host: new URL(origin).host, "x-styrimp-portal": mode }
    const ticket = randomBytes(32).toString("hex")
    let params, submitted, exchanged = false
    const send = async (input, init) => {
      const url = String(input)
      if (url.startsWith("http://api.test/")) {
        assert.equal(init.headers.Authorization, "Bearer original")
        if (url.endsWith("/trial")) return Response.json({ ticket, clientId: app.clientId, target: "prepared" })
        assert.ok(url.endsWith("/trial-result"))
        submitted = JSON.parse(init.body)
        return Response.json({ passed: submitted.token === "synthetic" })
      }
      if (url === issuer + "/.well-known/openid-configuration")
        return Response.json({ issuer, authorization_endpoint: issuer + "/authorize", token_endpoint: issuer + "/token",
          userinfo_endpoint: issuer + "/userinfo", code_challenge_methods_supported: ["S256"] })
      assert.equal(url, issuer + "/token")
      assert.equal(createHash("sha256").update(init.body.get("code_verifier")).digest("base64url"), params.get("code_challenge"))
      assert.equal(init.body.get("redirect_uri"), auth)
      exchanged = true
      const iat = Math.floor(Date.now() / 1000)
      const signed = part({ alg: "RS256", kid: "local" }) + "." + part({ iss: issuer, aud: app.clientId, sub: "member",
        tid: tenant, oid: randomUUID(), nonce: params.get("nonce"), iat, exp: iat + 3600 })
      const id_token = signed + "." + sign("RSA-SHA256", Buffer.from(signed), privateKey).toString("base64url")
      return Response.json({ id_token, access_token: "synthetic", token_type: "Bearer",
        refresh_token: outcome === "missing-refresh" ? undefined : "synthetic-refresh", expires_in: 3600 })
    }
    const deps = { pair: async () => app, send }
    const response = await beginTrial(new Request(start, { method: "POST", headers, body: JSON.stringify({ expectedRevision: randomUUID() }) }), admin, deps)
    assert.equal(response.status, 200)
    const body = await response.text()
    assert.ok(!body.includes(ticket) && !body.includes(app.clientSecret))
    params = new URL(JSON.parse(body).url).searchParams
    assert.equal(params.get("redirect_uri"), auth)
    assert.equal(params.get("prompt"), "login")
    assert.equal(params.get("client_id"), app.clientId)
    assert.ok(params.get("nonce"))
    const cookies = response.headers.getSetCookie()
    assert.ok(cookies.every(c => c.startsWith("__Host-msp-trial.") && c.includes("HttpOnly") && c.includes("Secure")))
    const cookie = cookies.map(c => c.split(";")[0]).join("; ") + "; __Host-authjs.session-token=original"
    const call = (state, session = admin) => trialCallback(new Request(auth + "?" +
      new URLSearchParams({ state, ...(outcome === "cancel" ? { error: "access_denied" } : { code: "synthetic-code" }) }),
      { headers: { ...headers, cookie } }), session, deps)
    const normal = await encode({ secret: root, salt: "encodedState", token: { random: "normal" } })
    assert.equal(await call(normal), null)
    const result = await call(params.get("state"), outcome === "session-ended" ? async () => null : admin)
    assert.equal(result.status, 303)
    assert.ok(result.headers.getSetCookie().every(c => c.startsWith("__Host-msp-trial.") && c.includes("Max-Age=0")))
    assert.equal(exchanged, outcome === "ok" || outcome === "missing-refresh")
    assert.equal(result.headers.get("location"), origin + (outcome === "session-ended" ? "/msp/login?error=TrialSession"
      : "/msp/settings/client-secrets?trial=" + (outcome === "ok" ? "passed" : "failed")))
    if (outcome === "session-ended") assert.equal(submitted, undefined)
    else {
      assert.equal(submitted.ticket, ticket)
      assert.equal(submitted.token, outcome === "ok" ? "synthetic" : undefined)
      assert.equal(submitted.error, outcome === "ok" ? undefined : outcome === "cancel" ? "Microsoft" : "Refresh")
    }
  })
}
