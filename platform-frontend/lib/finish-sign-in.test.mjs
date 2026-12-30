import assert from "node:assert/strict"
import test from "node:test"
import { finishSignIn } from "./finish-sign-in.ts"

const answer = (status, body) => async () => ({ ok: status < 400, status, json: async () => body })

test("the token of the user goes to the API and nowhere else", async () => {
  const calls = []
  assert.deepEqual(await finishSignIn("http://api", "token", async (...call) => { calls.push(call); return { ok: true, status: 200, json: async () => ({ userId: "u" }) } }), { state: "ready" })
  assert.equal(calls.length, 1)
  assert.equal(calls[0][0], "http://api/api/auth/sync-login")
  assert.equal(calls[0][1].method, "POST")
  assert.deepEqual(calls[0][1].headers, { Authorization: "Bearer token" })
  await finishSignIn("http://api", "token", async (...call) => { calls.push(call); return answer(200, { userId: "u" })() }, true)
  assert.equal(calls[1][1].headers["X-STYRIMP-Staff-Callback"], "1")
})

test("a refusal keeps the reason, anything else can be tried again", async () => {
  assert.deepEqual(await finishSignIn("", "t", answer(403, { message: "Suspended." })), { state: "refused", message: "Suspended." })
  assert.deepEqual(await finishSignIn("", "t", answer(500, { message: "internal" })), { state: "failed" })
  assert.deepEqual(await finishSignIn("", "t", async () => { throw new TypeError("fetch failed") }), { state: "failed" })
  assert.deepEqual(await finishSignIn("", "t", answer(200, {})), { state: "failed" })
  assert.deepEqual(await finishSignIn("", "t", async () => ({ ok: true, status: 200, json: async () => { throw new SyntaxError("<html>") } })), { state: "failed" })
  assert.deepEqual(await finishSignIn("", undefined, answer(200, {})), { state: "failed" })
})

test("a throttle keeps its message and the time to wait", async () => {
  const busy = async () => ({ ok: false, status: 429, headers: { get: () => "125" }, json: async () => ({ message: "Partner Center is busy. Try again in about 3 minutes." }) })
  const before = Date.now()
  const first = await finishSignIn("", "t", busy)
  assert.deepEqual({ ...first, until: undefined }, { state: "busy", message: "Partner Center is busy. Try again in about 3 minutes.", seconds: 125, until: undefined })
  assert.ok(first.until >= before + 125_000)
  const bare = async () => ({ ok: false, status: 429, json: async () => null })
  assert.deepEqual({ ...await finishSignIn("", "t", bare), until: undefined }, { state: "busy", message: "Partner Center is busy. Try again in a minute.", seconds: 60, until: undefined })
})
