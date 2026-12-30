import test from "node:test"
import assert from "node:assert/strict"
import { RenewalReader, planningIssue } from "./renewal-planner.ts"
import { endOfTermLabel } from "./reducible-seats.ts"

const now = Date.parse("2027-03-28T01:15:00Z")
const report = { readAt: new Date(now).toISOString(), endOfTerm: { state: "renew" }, reported: false, windows: [], total: null }
const flush = async () => { for (let i = 0; i < 5; i++) await Promise.resolve() }
function clock(t) {
  t.mock.timers.enable({ apis: ["setTimeout", "Date"], now })
  return async (ms = 200) => { t.mock.timers.tick(ms); await flush() }
}

test("only wanted rows, two in flight, one read per row and at most 50 per view", async t => {
  const tick = clock(t)
  const calls = [], finish = [], answers = []
  const reader = new RenewalReader((id, signal) => {
    calls.push(id)
    return new Promise(resolve => finish.push(() => resolve({ report: signal.aborted ? null : report })))
  })
  const watch = id => reader.watch(id, id, answer => answers.push(answer))
  watch("one")
  watch("one")
  const hide = watch("hidden")
  hide()
  for (let n = 2; n <= 55; n++) watch(String(n))
  await tick()
  await tick()
  assert.deepEqual(calls, ["one", "2"])
  while (finish.length) {
    finish.shift()()
    await flush()
    await tick()
  }
  assert.equal(calls.length, 50)
  assert.equal(answers.filter(Boolean).length, 51)
  assert.equal(answers.filter(answer => answer === null).length, 5)
})

test("a missing or failed answer stays unknown and other rows still load", async t => {
  const tick = clock(t)
  const answers = []
  const reader = new RenewalReader(async id => {
    if (id === "failed") throw new Error()
    if (id === "missing") return { report: null }
    if (id === "undated") return { report: { ...report, readAt: undefined } }
    return { report }
  })
  for (const id of ["failed", "missing", "undated", "known"]) {
    reader.watch(id, id, result => answers.push(endOfTermLabel(result?.endOfTerm)))
    await tick()
  }
  assert.deepEqual(answers, ["Unknown", "Unknown", "Unknown", "Renews"])
})

test("429 stops this run and Retry-After also holds the next filter", async t => {
  const tick = clock(t)
  const pause = { until: 0 }, calls = [], answers = []
  const run = () => new RenewalReader(async id => {
    calls.push(id)
    return id === "1" ? { report: null, throttled: true, retryAfter: "30" } : { report }
  }, pause)
  const read = (reader, id) => reader.watch(id, id, value => answers.push(value))
  const reader = run()
  read(reader, "1")
  read(reader, "2")
  await flush()
  await tick(29_999)
  read(run(), "3")
  assert.deepEqual(answers, [null, null, null])
  await tick(1)
  read(reader, "4")
  read(run(), "5")
  await flush()
  assert.deepEqual(calls, ["1", "5"])
})

test("eligibility fails closed and elapsed freshness stays 48 hours across Vienna clock changes", () => {
  const item = { status: "Active", quantity: 3, renewalRequest: { possible: true, date: "2027-11-02" },
    renewalPlan: { stale: false }, lastSeenAt: new Date(now).toISOString() }
  for (const instant of [now, Date.parse("2027-10-31T02:15:00Z")]) {
    const row = { ...item, lastSeenAt: new Date(instant - 48 * 3600_000).toISOString() }
    assert.equal(planningIssue(row, true, instant), null)
    assert.match(planningIssue(row, true, instant + 1), /Sync licenses/)
  }
  assert.ok(planningIssue(item, false, now))
  for (const patch of [{ status: "suspended" }, { renewalPlan: undefined }, { renewalPlan: { stale: true } },
    { renewalPlan: { openRequestId: "existing" } }, { renewalPlan: { unavailableReason: "Check IDs" } },
    { renewalRequest: { possible: true, date: "2027-02-29" } }, { renewalRequest: { possible: true, date: null } }])
    assert.ok(planningIssue({ ...item, ...patch }, true, now))
})

test("leaving a row cancels its pending read unless the drawer still needs it", async () => {
  let signal, finish
  const reader = new RenewalReader((_, active) => {
    signal = active
    return new Promise(resolve => { finish = resolve })
  })
  const results = []
  const leave = reader.watch("row", "row", result => results.push(result))
  const close = reader.watch("row", "row", result => results.push(result))
  leave()
  assert.equal(signal.aborted, false)
  close()
  assert.equal(signal.aborted, true)
  finish({ report })
  await flush()
  assert.deepEqual(results, [])
})
