import assert from "node:assert/strict"
import test from "node:test"
import { generateKeyPairSync, randomBytes, sign, createHash } from "node:crypto"
import { maxHeaderSize } from "node:http"
import { Auth } from "@auth/core"
import { decode } from "next-auth/jwt"
import { customerApp, customerConfig, customerStatus, clearOtherSession, needsConsent } from "./customer-auth.ts"

const app = { clientId: "11111111-2222-3333-4444-555555555555", clientSecret: randomBytes(32).toString("hex") }
const first = "11111111-1111-1111-1111-111111111111"
const second = "22222222-2222-2222-2222-222222222222"
const oid = "33333333-3333-3333-3333-333333333333"
const microsoft = "https://login.microsoftonline.com"
const base = "https://portal.example.test/api/customer-auth/"
const { publicKey, privateKey } = generateKeyPairSync("rsa", { modulusLength: 2048 })
const part = value => Buffer.from(JSON.stringify(value)).toString("base64url")
const mint = claims => {
  const input = part({ alg: "RS256", kid: "local" }) + "." + part(claims)
  return input + "." + sign("RSA-SHA256", Buffer.from(input), privateKey).toString("base64url")
}
process.env.AUTH_SECRET = randomBytes(32).toString("hex")
process.env.PLATFORM_API_URL = "http://api.test"

// The only transport is this in-memory issuer and API. Run the installed Auth.js
// authorization code path, including real sealed cookies and signed ID tokens.
async function login({ tid = first, override = {}, status = "approved", missing, wrongKey = false } = {}) {
  const jar = new Map([["__Secure-authjs.session-token.0", "previous"], ["__Host-authjs.csrf-token", "x".repeat(150)]])
  let auth, posts = 0, access, refresh
  const send = async (url, init) => {
    if (url === microsoft + "/organizations/oauth2/v2.0/token") {
      const body = init.body
      assert.equal(body.get("client_secret"), app.clientSecret)
      assert.equal(createHash("sha256").update(body.get("code_verifier")).digest("base64url"), auth.get("code_challenge"))
      const iat = Math.floor(Date.now() / 1000)
      const id = mint({ iss: microsoft + "/" + tid + "/v2.0", aud: app.clientId, sub: "member", tid, oid,
        iat, exp: iat + 3600, nonce: auth.get("nonce"), name: "Member", preferred_username: "member@example.test", ...override })
      access = mint({ tid, oid, roles: ["Partner.Admin"], filler: "a".repeat(2700) }).padEnd(4096, "a")
      refresh = "r".repeat(2048)
      return Response.json({ id_token: id, access_token: access, refresh_token: refresh, token_type: "Bearer", expires_in: 3600 })
    }
    if (url === microsoft + "/common/discovery/v2.0/keys")
      return Response.json({ keys: [{ ...publicKey.export({ format: "jwk" }), kid: "local", use: "sig",
        issuer: microsoft + "/" + (wrongKey ? second : "{tenantid}") + "/v2.0" }] })
    assert.equal(url, "http://api.test/api/v1/customer-sign-in")
    assert.equal(init.headers.Authorization, "Bearer " + access)
    assert.equal(init.method, "POST")
    posts++
    return status === "down" ? new Response(null, { status: 503 }) : Response.json({ status })
  }
  const cookie = () => [...jar].map(([k, v]) => k + "=" + v).join("; ")
  const run = async (path, form) => {
    const req = new Request(base + path, { headers: { cookie: cookie() }, ...(form && { method: "POST", body: new URLSearchParams(form) }) })
    const response = await Auth(req, customerConfig(app, true, send))
    if (path.startsWith("callback/")) clearOtherSession(req, response, true)
    for (const header of response.headers.getSetCookie()) {
      const [name, value] = header.split(";", 1)[0].split("=")
      if (value) jar.set(name, value)
      else jar.delete(name)
    }
    return response
  }
  const { csrfToken } = await (await run("csrf")).json()
  const start = await run("signin/customer", { csrfToken, callbackUrl: "https://other.example.test/msp" })
  auth = new URL(start.headers.get("location")).searchParams
  assert.equal(auth.get("redirect_uri"), base + "callback/customer")
  assert.equal(auth.get("code_challenge_method"), "S256")
  for (const name of ["csrf", "callback", "state", "nonce", "pkce"]) assert.ok(jar.has("__Host-customer." + name))
  if (missing) jar.delete("__Host-customer." + missing)
  const result = await run("callback/customer?code=local&state=" + auth.get("state"))
  const value = [...jar].filter(([key]) => key.startsWith("__Host-customer.session")).map(([, v]) => v).join("")
  const token = value && await decode({ token: value, secret: customerConfig(app, true).secret, salt: "__Host-customer.session" })
  return { token, posts, jar, run, access, refresh, location: result.headers.get("location"), bytes: Buffer.byteLength(cookie()) }
}

test("two organisation issuers, fixed return, separate cookies and compact session", async t => {
  for (const tid of [first, second]) {
    const { token, posts, jar, bytes, access, refresh, location, run } = await login({ tid })
    assert.equal(posts, 1)
    assert.equal(location, "https://portal.example.test/dashboard")
    assert.equal(token.accessToken, access)
    assert.equal(token.refreshToken, refresh)
    assert.equal(token.email, "member@example.test")
    assert.deepEqual(Object.keys(token).sort(), ["accessToken","accessTokenExpiresAt","email","exp","iat","jti","name","refreshToken"].sort())
    assert.ok(!jar.has("__Secure-authjs.session-token.0"))
    t.diagnostic("Cookie header bytes " + bytes)
    assert.ok(bytes + 4096 < Math.min(maxHeaderSize, 16384))
    jar.set("__Secure-authjs.session-token", "staff")
    const { csrfToken } = await (await run("csrf")).json()
    await run("signout", { csrfToken, callbackUrl: "/login" })
    assert.equal(jar.get("__Secure-authjs.session-token"), "staff")
    assert.ok(![...jar.keys()].some(key => key.includes("customer.session")))
  }
})

test("bad issuer, identity, audience, tenant key and missing checks cannot request access", async () => {
  for (const options of [{ override: { iss: microsoft + "/" + second + "/v2.0" } }, { override: { tid: second } },
    { override: { oid: undefined } }, { override: { tid: undefined } }, { override: { oid: "bad" } },
    { tid: "9188040d-6c67-4c5b-b112-36a304b66dad" }, { override: { aud: second } },
    { override: { nonce: undefined } }, { missing: "nonce" }, { missing: "state" }, { missing: "pkce" }, { wrongKey: true }]) {
    const result = await login(options)
    assert.equal(result.posts, 0)
    assert.ok(!result.token)
    assert.ok(result.jar.has("__Secure-authjs.session-token.0"))
  }
})

test("pending and refused sessions end at access expiry, API outage issues no session", async () => {
  for (const status of ["pending", "refused"]) {
    const { token, posts } = await login({ status })
    assert.equal(posts, 1)
    assert.ok(token.accessToken)
    assert.ok(!token.refreshToken)
    assert.equal(await customerConfig(app, true).callbacks.jwt({ token: { ...token, accessTokenExpiresAt: 0 } }), null)
    assert.equal(await customerStatus("x", "GET", async () => Response.json({ status })), status)
  }
  const result = await login({ status: "down" })
  assert.equal(result.posts, 1)
  assert.ok(!result.token)
  assert.equal(await customerStatus("x", "GET", async () => { throw Error() }), "failed")
})

test("refresh distinguishes outage and rejection", async () => {
  const token = { accessTokenExpiresAt: 0, refreshToken: "fixture" }
  const refresh = send => customerConfig(app, true, send).callbacks.jwt({ token })
  assert.equal(await refresh(async () => Response.json({ error: "invalid_grant" }, { status: 400 })), null)
  assert.equal((await refresh(async () => { throw Error() })).error, "RefreshAccessTokenError")
})

test("absent or half configured app is off and staff login clears customer chunks", () => {
  delete process.env.CUSTOMER_PORTAL_CLIENT_ID
  delete process.env.CUSTOMER_PORTAL_CLIENT_SECRET
  assert.equal(customerApp(), null)
  process.env.CUSTOMER_PORTAL_CLIENT_ID = app.clientId
  assert.equal(customerApp(), null)
  process.env.CUSTOMER_PORTAL_CLIENT_SECRET = app.clientSecret
  assert.deepEqual(customerApp(), app)
  const request = new Request(base, { headers: { cookie: "__Host-customer.session.0=a; __Host-customer.session.1=b" } })
  const response = new Response(null, { headers: { "Set-Cookie": "__Secure-authjs.session-token=value" } })
  clearOtherSession(request, response, false)
  assert.equal(response.headers.getSetCookie().filter(line => line.includes("Max-Age=0")).length, 2)
})

test("administrator consent is distinct from cancelling sign-in", () => {
  assert.equal(needsConsent("consent_required"), true)
  assert.equal(needsConsent("access_denied", "AADSTS90094: sample"), true)
  assert.equal(needsConsent("access_denied", "AADSTS65004: sample"), false)
})

test("refresh rotates credentials only for the same organisation and user", async () => {
  const token = { accessTokenExpiresAt: 0, accessToken: mint({ tid: first, oid }), refreshToken: "before" }
  const renew = tid => customerConfig(app, true, async (url, init) => {
    assert.equal(url, microsoft + "/organizations/oauth2/v2.0/token")
    assert.equal(init.body.get("grant_type"), "refresh_token")
    assert.equal(init.body.get("refresh_token"), "before")
    return Response.json({ access_token: mint({ tid, oid }), refresh_token: "after", expires_in: 3600 })
  }).callbacks.jwt({ token })
  const renewed = await renew(first)
  assert.equal(renewed.refreshToken, "after")
  assert.ok(renewed.accessTokenExpiresAt > Date.now())
  assert.equal(await renew(second), null)
})

test("customer redirects stay on this portal even for a console URL on the same host", () => {
  const baseUrl = "https://portal.example.test"
  const { redirect } = customerConfig(app, true).callbacks
  for (const url of ["https://other.example.test", "//other.example.test", "/msp", baseUrl + "/msp/overview"])
    assert.equal(redirect({ baseUrl, url }), baseUrl + "/dashboard")
})
