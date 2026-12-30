import test from "node:test"
import assert from "node:assert/strict"
import { RenewalReader, planningIssue } from "./renewal-planner.ts"
import { currentSeats, endOfTermLabel, laterReading, notChecked, pauseUntil, seatPause, SeatReader, subscribePause } from "./reducible-seats.ts"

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
  assert.equal(answers.filter(answer => answer === report).length, 51)
  assert.equal(answers.filter(answer => answer === notChecked).length, 5)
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
  assert.deepEqual(answers, [notChecked, notChecked, notChecked])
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

test("the age of Microsoft's reading limits reuse and each return window expires independently", async t => {
  const tick = clock(t)
  const windows = [300, 600].map(ms => ({ quantity: 3, until: new Date(now + ms).toISOString() }))
  const reading = { ...report, readAt: new Date(now - 119_000).toISOString(), reported: true, total: 6, windows }
  let calls = 0
  const reader = new RenewalReader(async () => { calls++; return { report: reading } })
  const results = []
  const read = () => reader.watch("key", "row", result => results.push(result))
  read()
  await flush()
  await tick(300)
  read()
  await tick(300)
  read()
  assert.deepEqual(results.map(r => r.total), [6, 3, 0])
  assert.equal(calls, 1)
  await tick(400)
  read()
  await flush()
  assert.equal(calls, 2)
  assert.equal(results.at(-1), notChecked)
})

test("409 preserves the renewal-in-progress notice without a timestamp", async t => {
  clock(t)
  const progress = { reported: false, windows: [], total: null, renewalInProgress: true }
  const reader = new RenewalReader(async () => ({ report: progress }))
  const results = []
  reader.watch("row", "row", result => results.push(result))
  await flush()
  assert.equal(results[0].renewalInProgress, true)
  assert.equal(currentSeats(results[0], now + 119_999).renewalInProgress, true)
  assert.equal(currentSeats(results[0], now + 120_000), notChecked)
})

for (const before of [true, false]) test("a row can return " + (before ? "before" : "after") + " its cancelled read settles", async t => {
  const tick = clock(t)
  let finish, calls = 0
  const reader = new RenewalReader(async () => ++calls === 1 ? new Promise(done => finish = done) : { report })
  const results = []
  const read = () => reader.watch("row", "row", result => results.push(result))
  const leave = read()
  leave()
  if (before) read()
  finish({ report: null })
  await flush()
  if (!before) read()
  await tick()
  assert.equal(calls, 2)
  assert.deepEqual(results, [report])
})

test("aborted attempts count towards the 50 limit", async t => {
  const tick = clock(t)
  let calls = 0
  const reader = new RenewalReader(async () => { calls++; return { report } })
  const results = []
  for (let i = 0; i <= 50; i++) {
    const leave = reader.watch("key", "row", result => results.push(result))
    leave()
    await tick()
  }
  assert.equal(calls, 50)
  assert.deepEqual(results, [notChecked])
})

for (const plannerFirst of [true, false]) test("a 429 in the " + (plannerFirst ? "planner" : "cart") + " pauses both readers", async t => {
  const tick = clock(t)
  const calls = [], pause = { until: 0 }, results = []
  const load = async id => {
    calls.push(id)
    return calls.length === 1 ? { report: null, throttled: true, retryAfter: "30" } : { report }
  }
  const cart = new SeatReader(load, (_, value) => results.push(value), new Map(), pause)
  const readCart = () => cart.want([["cart", "cart#1"]])
  const readPlan = () => new RenewalReader(load, pause).watch("key", "plan", value => results.push(value))
  const [first, second] = plannerFirst ? [readPlan, readCart] : [readCart, readPlan]
  first()
  await flush()
  await tick(29_999)
  second()
  assert.equal(calls.length, 1)
  assert.deepEqual(results, [notChecked, notChecked])
  await tick(1)
  second()
  await flush()
  assert.equal(calls.length, 2)
  assert.equal(results.at(-1), report)
  cart.close()
})

test("Check again follows the shared pause and a later 429 can extend it", async t => {
  const tick = clock(t)
  t.after(() => { seatPause.until = 0 })
  const changes = []
  const stop = subscribePause(() => changes.push(pauseUntil()))
  const load = async id => ({ report: null, throttled: true, retryAfter: id === "plan" ? "5" : "10" })
  const cart = new SeatReader(load, () => {}, new Map())
  new RenewalReader(load).watch("key", "plan", () => {})
  cart.want([["cart", "cart#1"]])
  await flush()
  assert.equal(pauseUntil(), now + 10_000)
  await tick(9999)
  assert.equal(changes.at(-1), now + 10_000)
  await tick(1)
  assert.equal(changes.at(-1), 0)
  stop()
  cart.close()
})

test("the open row and drawer follow each other's refreshed reading until unsubscribed", async t => {
  const tick = clock(t)
  const row = [], drawer = []
  let calls = 0
  const reader = new RenewalReader(async () => ({
    report: { ...report, readAt: new Date(Date.now()).toISOString(), total: ++calls },
  }))
  const leave = reader.watch("key", "row", answer => row.push(answer.total))
  await flush()
  await tick(120_000)
  reader.watch("key", "row", answer => drawer.push(answer.total))
  await flush()
  assert.deepEqual(row, [1, 2])
  assert.deepEqual(drawer, [2])
  leave()
  await tick(120_000)
  reader.watch("key", "row", () => {})
  await flush()
  assert.deepEqual(row, [1, 2])
  assert.deepEqual(drawer, [2, 3])
})

test("a fresher cart reading for the row takes precedence until the planner catches up", () => {
  const cart = { ...report, readAt: new Date(now + 1000).toISOString(), total: 3 }
  assert.equal(laterReading(report, cart), cart)
  assert.equal(laterReading(cart, report), cart)
  assert.equal(laterReading(cart, notChecked), cart)
  assert.equal(laterReading(notChecked, cart), cart)
})

test("server time governs the planner and return windows even on a fast or slow browser", async t => {
  const tick = clock(t)
  for (const skew of [3600_000, -3600_000]) {
    const server = Date.now() + skew
    // The HTTP date has whole seconds, and its second counts as over: 999 ms.
    const windows = [{ quantity: 3, until: new Date(server + 1499).toISOString() }]
    const reading = { ...report, readAt: new Date(server - 118_001).toISOString(), reported: true, total: 3, windows }
    let calls = 0
    const reader = new RenewalReader(async () => {
      calls++
      return { serverDate: new Date(server).toUTCString(), report: reading }
    })
    let last
    const watch = () => reader.watch("key", "row", value => last = value)
    watch()
    await flush()
    assert.equal(last.total, 3)
    await tick(500)
    watch()
    assert.equal(last.total, 0)
    assert.equal(calls, 1)
    await tick(500)
    assert.equal(currentSeats(last, Date.now()), notChecked)
    watch()
    await flush()
    assert.equal(calls, 2)
  }
})
