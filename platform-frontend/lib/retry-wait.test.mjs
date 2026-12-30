import assert from "node:assert/strict"
import test from "node:test"
import { Busy, busyError, busyUntil, retryDelay, retryLabel, retryWindow, laterWait } from "./retry-wait.ts"
import { registerTenant } from "./partner-center-page.ts"

const now = Date.parse("2026-12-30T12:00:00Z")
const answer = (status, header) => ({ status, headers: { get: name => (name === "retry-after" ? header : null) } })

test("a header becomes a bounded wait", () => {
  assert.equal(retryDelay("120", now), 120_000)
  assert.equal(retryDelay("0", now), 1000)
  assert.equal(retryDelay("99999999", now), 24 * 3_600_000)
  assert.equal(retryDelay(new Date(now + 5000).toUTCString(), now), 5000)
  assert.equal(retryDelay("Wed, 30 Dec 2026 11:00:00 GMT", now), 60_000)
  for (const value of [null, undefined, "", "soon", "-5"]) assert.equal(retryDelay(value, now), 60_000)
})

test("only a 429 locks the retry", () => {
  assert.equal(busyUntil(answer(429, "30"), now), now + 30_000)
  assert.equal(busyUntil(answer(429, null), now), now + 60_000)
  assert.equal(busyUntil(answer(502, "30"), now), null)
  assert.equal(busyUntil(answer(200, null), now), null)
})

test("a page rendered on the server gets whole seconds and the end of the wait", () => {
  assert.deepEqual(retryWindow("90", now), { seconds: 90, until: now + 90_000 })
  assert.deepEqual(retryWindow(null, now), { seconds: 60, until: now + 60_000 })
  assert.deepEqual(retryWindow("99999999", now), { seconds: 86_400, until: now + 86_400_000 })
})

test("a throttled answer with a message becomes a refusal that names the time", () => {
  const before = Date.now()
  const busy = busyError(answer(429, "30"), "Partner Center is busy.")
  assert.ok(busy instanceof Busy && busy.message === "Partner Center is busy." && busy.retryAt >= before + 30_000)
  assert.equal(busyError(answer(429, "30"), undefined), null)
  assert.equal(busyError(answer(502, "30"), "Could not."), null)
})

test("the label names the time in Vienna", () => {
  assert.equal(retryLabel(now + 120_000, now), "Try again after 13:02")
  assert.match(retryLabel(now + 20 * 3_600_000, now), /^Try again after 31\.12\.2026, 09:00$/)
  assert.equal(new Busy("Busy.", 5).retryAt, 5)
})

test("adding a customer during a throttle keeps the message and the time", async () => {
  const request = async () => ({
    ok: false, status: 429, headers: { get: () => "90" },
    json: async () => ({ message: "Partner Center is busy. Try again in about a minute. The customer was not created." }),
  })
  const before = Date.now()
  await assert.rejects(registerTenant(request, { tenantId: "t", name: "n" }), error =>
    error instanceof Busy && error.retryAt >= before + 90_000 && error.message.startsWith("Partner Center is busy."))
  const broken = async () => ({ ok: false, status: 502, headers: { get: () => null }, json: async () => ({ message: "Could not verify." }) })
  await assert.rejects(registerTenant(broken, { tenantId: "t", name: "n" }), error => !(error instanceof Busy) && error.message === "Could not verify.")
})

test("of two answers that arrive side by side the longer wait counts in either order", () => {
  const none = { until: 0, since: 0 }, long = now + 3_600_000, short = now + 30_000
  assert.deepEqual(laterWait(laterWait(none, long, now), short, now + 5), { until: long, since: now })
  assert.deepEqual(laterWait(laterWait(none, short, now), long, now + 5), { until: long, since: now + 5 })
})
