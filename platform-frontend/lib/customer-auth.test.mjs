import { readFileSync } from "node:fs"
import assert from "node:assert/strict"
import test from "node:test"
import { generateKeyPairSync, randomBytes, sign, createHash } from "node:crypto"
import { createServer, maxHeaderSize } from "node:http"
import { Auth } from "@auth/core"
import { refreshLimit } from "./customer-refresh.ts"
import { decode, encode } from "next-auth/jwt"
import { customerApp, customerConfig, customerStatus, clearOtherSession, endRefusedStaffSession, needsConsent } from "./customer-auth.ts"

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
async function login({ tid = first, override = {}, status = "approved", missing, wrongKey = false, barrier, partner,
  jar = new Map([["__Secure-authjs.session-token.0", "previous"], ["__Host-authjs.csrf-token", "x".repeat(150)]]) } = {}) {
  if (partner) {
    jar.delete("__Secure-authjs.session-token.0")
    for (let i = 0; i < partner.length; i += 3936)
      jar.set("__Secure-authjs.session-token." + i / 3936, partner.slice(i, i + 3936))
    jar.set("__Secure-authjs.callback-url", encodeURIComponent("https://portal.example.test/signed-in"))
  }
  let auth, posts = 0, access, refresh, problem
  const send = async (url, init) => {
    if (url === microsoft + "/organizations/oauth2/v2.0/token") {
      if (barrier) await barrier()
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
    if (status instanceof Response) return status
    return status === "down" ? new Response(null, { status: 503 }) : Response.json({ status })
  }
  const cookie = () => [...jar].map(([k, v]) => k + "=" + v).join("; ")
  const run = async (path, form) => {
    const req = new Request(base + path, { headers: { cookie: cookie() }, ...(form && { method: "POST", body: new URLSearchParams(form) }) })
    const response = await Auth(req, customerConfig(app, true, send, state => { problem = state }))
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
  const path = "callback/customer?code=" + "a".repeat(1200) + "&state=" + auth.get("state")
  const callbackCookie = cookie()
  const headerBytes = Buffer.byteLength("GET /api/customer-auth/" + path + " HTTP/1.1\r\nHost: portal.example.test\r\nCookie: " + cookie() + "\r\n\r\n")
  const result = await run(path)
  const value = [...jar].filter(([key]) => key.startsWith("__Host-customer.session")).map(([, v]) => v).join("")
  const token = value && await decode({ token: value, secret: customerConfig(app, true).secret, salt: "__Host-customer.session" })
  return { token, posts, jar, run, access, refresh, problem, headerBytes, callbackCookie, path, location: result.headers.get("location"), bytes: Buffer.byteLength(cookie()) }
}

test("customer sessions are bound to the current app ID across replacements", async () => {
  const salt = "__Host-customer.session"
  const token = await encode({ token: { sub: oid }, salt, secret: customerConfig(app, true).secret })
  const rotated = customerConfig({ ...app, clientSecret: "replacement" }, true)
  assert.equal((await decode({ token, salt, secret: rotated.secret })).sub, oid)
  const changed = customerConfig({ ...app, clientId: second }, true)
  await assert.rejects(decode({ token, salt, secret: changed.secret }))
})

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
    // Only a personal account gets its own explanation. Everything else stays unspecific.
    assert.equal(result.problem, options.tid ? "account" : undefined)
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

test("signing out before changing organisations clears all chunks and the next session has only the new account", async () => {
  const prior = await login()
  assert.equal((await (await prior.run("session")).json()).user.tid, first)
  const { csrfToken } = await (await prior.run("csrf")).json()
  await prior.run("signout", { csrfToken, callbackUrl: "/login" })
  assert.equal(await (await prior.run("session")).json(), null)
  assert.ok(![...prior.jar.keys()].some(key => key.includes("customer.session")))
  const next = await login({ jar: prior.jar, tid: second, override: { name: "Fabrikam" } })
  const session = await (await next.run("session")).json()
  assert.equal(session.user.tid, second)
  assert.equal(session.user.name, "Fabrikam")
  assert.equal(session.accessToken, next.access)
  assert.notEqual(session.accessToken, prior.access)
})

test("an invalid customer app secret ends the session at expiry, a temporary outage can recover", async t => {
  let now = Date.now(), calls = 0
  t.mock.method(Date, "now", () => now)
  const token = { accessTokenExpiresAt: Date.now() + 30000, accessToken: mint({ tid: first, oid }), refreshToken: "secret-test" }
  const refresh = (data, status) => customerConfig(app, true, async () => {
    calls++
    return Response.json(data, { status })
  }).callbacks.jwt({ token })
  assert.equal(await refresh({ error: "invalid_client" }, 401), token)
  now = token.accessTokenExpiresAt - 1
  assert.equal(await refresh({ error: "invalid_client" }, 401), token)
  assert.equal(calls, 1)
  now++
  assert.equal(await refresh({ error: "invalid_client" }, 400), null)
  assert.equal(calls, 2)
  assert.equal((await refresh({ error: "temporarily_unavailable" }, 503)).error, "RefreshAccessTokenError")
  const access = mint({ tid: first, oid, fresh: true })
  assert.equal((await refresh({ access_token: access, expires_in: 3600 }, 200)).accessToken, access)
})

test("refresh distinguishes outage and rejection", async () => {
  const token = { accessTokenExpiresAt: 0, accessToken: mint({ tid: first, oid }), refreshToken: "fixture" }
  const refresh = send => customerConfig(app, true, send).callbacks.jwt({ token })
  assert.equal(await refresh(async () => Response.json({ error: "invalid_grant" }, { status: 400 })), null)
  assert.equal(await refresh(async () => { throw Error() }), null)
  token.refreshToken = "outage"
  let calls = 0
  for (let i = 0; i < 2; i++)
    assert.equal((await refresh(async () => { calls++; throw Error() })).error, "RefreshAccessTokenError")
  assert.equal(calls, 2)
})

test("absent or half configured app is off and staff login clears customer chunks", async t => {
  const warn = t.mock.method(console, "warn", () => {})
  delete process.env.CUSTOMER_PORTAL_CLIENT_ID
  delete process.env.CUSTOMER_PORTAL_CLIENT_SECRET
  assert.equal(await customerApp(), null)
  process.env.CUSTOMER_PORTAL_CLIENT_ID = app.clientId
  assert.equal(await customerApp(), null)
  process.env.CUSTOMER_PORTAL_CLIENT_SECRET = app.clientSecret
  process.env.AZURE_AD_CLIENT_ID = " " + app.clientId + " "
  assert.equal(await customerApp(), null)
  assert.equal(warn.mock.callCount(), 1)
  delete process.env.AZURE_AD_CLIENT_ID
  assert.deepEqual(await customerApp(), app)
  const request = new Request(base, { headers: { cookie: "__Host-customer.session.0=a; __Host-customer.session.1=b" } })
  const response = new Response(null, { headers: { "Set-Cookie": "__Secure-authjs.session-token=value" } })
  clearOtherSession(request, response, false)
  assert.equal(response.headers.getSetCookie().filter(line => line.includes("Max-Age=0")).length, 2)
})

test("switching host modes retires the preceding staff session after sign-in", () => {
  for (const [before, after] of [["__Secure-", "__Host-"], ["__Host-", "__Secure-"]]) {
    const cookie = before + "authjs.session-token.0=prior; " + after + "authjs.session-token=current"
    const response = new Response(null, { headers: { "Set-Cookie": after + "authjs.session-token=value" } })
    clearOtherSession(new Request(base, { headers: { cookie } }), response, false)
    const cleared = response.headers.getSetCookie().filter(line => line.includes("Max-Age=0"))
    assert.equal(cleared.length, 1)
    assert.ok(cleared[0].startsWith(before + "authjs.session-token.0="))
  }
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
    assert.equal(init.body.get("refresh_token"), token.refreshToken)
    return Response.json({ access_token: mint({ tid, oid }), refresh_token: "after", expires_in: 3600 })
  }).callbacks.jwt({ token })
  const renewed = await renew(first)
  assert.equal(renewed.refreshToken, "after")
  assert.ok(renewed.accessTokenExpiresAt > Date.now())
  token.refreshToken = "different"
  assert.equal(await renew(second), null)
})

test("customer redirects stay on this portal even for a console URL on the same host", () => {
  const baseUrl = "https://portal.example.test"
  const { redirect } = customerConfig(app, true).callbacks
  for (const url of ["https://other.example.test", "//other.example.test", "/msp", baseUrl + "/msp/overview"])
    assert.equal(redirect({ baseUrl, url }), baseUrl + "/dashboard")
})

test("MFA and other token refusals differ from service failures and issue no session", async () => {
  for (const [status, expected] of [[Response.json({ code: "mfa_required" }, { status: 401 }), "mfa"],
    [new Response(null, { status: 401 }), "denied"], [new Response(null, { status: 429 }), "failed"],
    [new Response(null, { status: 502 }), "failed"]]) {
    const result = await login({ status })
    assert.equal(result.posts, 1)
    assert.equal(result.problem, expected)
    assert.ok(!result.token)
  }
})

test("interleaved callbacks keep separate tenant issuers", async () => {
  let release
  const started = new Promise(resolve => { release = resolve })
  const a = login({ barrier: () => started })
  const b = login({ tid: second, barrier: () => { release() } })
  for (const result of await Promise.all([a, b])) assert.ok(result.token)
})

test("refresh shares work, respects identity, expiry, sign-out and the size bound", async t => {
  t.mock.timers.enable({ apis: ["Date"], now: Date.now() })
  const accessToken = mint({ tid: first, oid })
  const token = { accessToken, refreshToken: "shared", accessTokenExpiresAt: 0 }
  let calls = 0
  const config = customerConfig(app, true, async () => {
    calls++
    return Response.json({ access_token: accessToken, expires_in: 3600 })
  })
  const run = (input = token) => config.callbacks.jwt({ token: input })
  await Promise.all([run(), run(), run()])
  t.mock.timers.tick(3539999)
  await run()
  assert.equal(calls, 1)
  t.mock.timers.tick(1)
  await run()
  assert.equal(calls, 2)
  assert.equal(await run({ ...token, accessToken: mint({ tid: second, oid }) }), null)
  assert.equal(calls, 3)
  await config.events.signOut({ token })
  await run()
  assert.equal(calls, 4)
  for (let i = 0; i < refreshLimit; i++) await run({ ...token, refreshToken: "other-" + i })
  await run()
  assert.equal(calls, refreshLimit + 5)
})

test("the web image accepts a customer callback with a full partner session still in the browser", async t => {
  const claims = { tid: first, oid, aud: app.clientId, sub: oid, iss: microsoft + "/" + first + "/v2.0",
    preferred_username: "staff@example.test", roles: ["Partner.Admin"] }
  const partner = await encode({ secret: process.env.AUTH_SECRET, salt: "__Secure-authjs.session-token", token: {
    tid: first, oid, sub: oid, name: "Staff member", email: claims.preferred_username, roles: claims.roles,
    rawClaims: claims, accessTokenClaims: { ...claims, scp: "access_as_user" },
    accessToken: "a".repeat(4096), refreshToken: "r".repeat(2048), idToken: "i".repeat(2048), accessTokenExpiresAt: Date.now() + 3600000,
  } })
  const { headerBytes, callbackCookie, path } = await login({ partner })
  t.diagnostic("Partner JWE bytes " + partner.length + ", callback bytes including request line, Host and Cookie " + headerBytes)
  async function check(limit) {
    const server = createServer({ maxHeaderSize: limit }, (_, res) => res.end())
    await new Promise(resolve => server.listen(0, "127.0.0.1", resolve))
    try {
      const response = await fetch("http://127.0.0.1:" + server.address().port + "/api/customer-auth/" + path,
        { headers: { cookie: callbackCookie } })
      return response.status
    } finally {
      server.close()
    }
  }
  const image = readFileSync(new URL("../../deploy/web.Dockerfile", import.meta.url), "utf8")
  assert.equal(await check(Number(image.match(/--max-http-header-size=(\d+)/)[1])), 200)
})

test("going back to a customer app cannot revive its previous cookie or refresh cache", async () => {
  const token = { accessTokenExpiresAt: 0, accessToken: mint({ tid: first, oid }), refreshToken: "before-switch" }
  let calls = 0
  const config = generation => customerConfig({ ...app, generation }, true, async () =>
    Response.json({ access_token: mint({ tid: first, oid, call: ++calls }), expires_in: 3600 }))
  const before = config()
  const restored = config("second-activation")
  assert.notEqual(before.secret, restored.secret)
  await before.callbacks.jwt({ token })
  await before.callbacks.jwt({ token })
  assert.equal(calls, 1)
  await restored.callbacks.jwt({ token })
  assert.equal(calls, 2)
})

test("a refused staff sign-in also ends the staff session that was open before", () => {
  const origin = "https://console.example.test"
  const request = new Request(origin, { headers: { cookie: "__Secure-authjs.session-token.0=a; __Host-authjs.session-token=b; __Host-customer.session=c; other=d" } })
  const cleared = location => endRefusedStaffSession(request, new Response(null, { status: 302, headers: location ? { location } : {} }))
    .headers.getSetCookie().map(line => { assert.match(line, /=; Max-Age=0; Path=\/; HttpOnly; SameSite=Lax; Secure$/); return line.split("=")[0] })
  for (const code of ["StaffMembership", "StaffGuest", "StaffAccess"])
    assert.deepEqual(cleared(origin + "/msp/login?error=" + code), ["__Secure-authjs.session-token.0", "__Host-authjs.session-token"])
  for (const location of [undefined, origin + "/signed-in?staff=1", origin + "/msp/login", origin + "/msp/login?error=OAuthCallbackError"])
    assert.deepEqual(cleared(location), [])
})
