import test from "node:test"
import assert from "node:assert/strict"
import { endOfTermLabel, notChecked, SeatReader, reductionSize, retryAfterMs, seatNotice, shownTerm, storedTerm } from "./reducible-seats.ts"

const now = Date.parse("2027-01-01T10:00:00Z")
const renewal = "2027-03-14"
const window = { quantity: 2, until: "2027-01-02T23:30:00Z" }
const report = { reported: true, total: 2, windows: [window] }

test("only positive lower targets on quantity changes need a read", () => {
  for (const q of ["", "0", "7", "8", "1.5"]) assert.equal(reductionSize("change_quantity", q, 7), 0)
  assert.equal(reductionSize("cancel", "2", 7), 0)
  assert.equal(reductionSize("change_quantity", "2", 7), 5)
})

test("seat deadlines use Vienna dates and expire while the cart remains open", () => {
  assert.equal(seatNotice(report, 2, null, now), "Up to 2 seats can be returned until 03.01.2027.")
  assert.equal(seatNotice(report, 5, renewal, now), "Only 2 of these 5 seats can be returned now (2 until 03.01.2027). The renewal date is 14.03.2027.")
  assert.equal(seatNotice(report, 2, null, Date.parse(window.until)), "No seats can be returned now.")
  const windows = [window, { quantity: 1, until: "2027-01-04T12:00:00Z" }]
  assert.match(seatNotice({ ...report, windows }, 3, null, now), /3 seats.*2 until 03.01.2027, 1 until 04.01.2027/)
})

test("only explicit instructions have an end-of-term label", () => {
  assert.equal(endOfTermLabel({ state: "renew" }), "Renews")
  assert.equal(endOfTermLabel({ state: "change", quantity: 3 }), "Renews with changes (3 seats)")
  assert.equal(endOfTermLabel({ state: "extended" }), "Extended service term")
  assert.equal(endOfTermLabel({ state: "cancel" }), "Cancels at term end")
  for (const input of [undefined, null, {}, { state: "other" }, { state: "change", quantity: -1 }, { state: "change" }])
    assert.equal(endOfTermLabel(input), "Unknown")
})

test("auto-renew off alone does not mean a subscription ends", () => {
  assert.equal(seatNotice({ ...report, total: 0, windows: [] }, 1, renewal, now, false), "No seats can be returned now. Auto-renew is off. Check what happens at term end.")
  assert.match(seatNotice(report, 5, renewal, now, false), /^Only 2 of these 5 .*Auto-renew is off. Check what happens at term end\.$/)
})

test("only a confirmed future renewal date is named and no return is promised", () => {
  const none = { ...report, total: 0, windows: [] }
  for (const date of [null, "2027-01-01", "2027-02-29", "2027-03-13T23:59:59Z"])
    assert.equal(seatNotice(none, 1, date, now), "No seats can be returned now.")
  assert.equal(seatNotice(none, 1, renewal, now, null), "No seats can be returned now.")
  assert.equal(seatNotice(none, 1, renewal, now), "No seats can be returned now. The renewal date is 14.03.2027.")
})

test("totals without dates, missing reports and failed reads are distinct", () => {
  assert.equal(seatNotice({ ...report, windows: [] }, 1, null, now), "Up to 2 seats can be returned now.")
  assert.match(seatNotice({ reported: false, total: null, windows: [] }, 1, null, now), /does not report/)
  assert.match(seatNotice(null, 1, null, now), /unavailable/)
  assert.match(seatNotice({ renewalInProgress: true }, 1, null, now), /Check again tomorrow/)
})

const flush = async () => { for (let i = 0; i < 5; i++) await Promise.resolve() }

function cart(t, answer) {
  t.mock.timers.enable({ apis: ["setTimeout", "Date"], now })
  const calls = [], stored = {}
  const held = new Map()
  const open = () => new SeatReader((id, signal) => {
    calls.push([id, (Date.now() - now) / 1000])
    return answer(id, signal)
  }, (key, value) => stored[key] = value, held)
  const reader = open()
  const pass = async seconds => { await flush(); for (let i = 0; i < seconds; i++) { t.mock.timers.tick(1000); await flush() } }
  return { reader, open, stored, pass, times: id => calls.filter(call => call[0] === id).map(call => call[1]) }
}
const a = ["a", "a#1"], b = ["b", "b#1"]

test("an open cart retries a failed read three times, whatever else is added", async t => {
  const c = cart(t, async () => ({ report: null }))
  c.reader.want([a]); await c.pass(20)
  c.reader.want([a, b]); await c.pass(130)
  assert.deepEqual(c.times("a"), [0, 16, 32, 48])
  assert.deepEqual(c.times("b"), [20, 36, 52, 68])
  await c.pass(60); c.reader.want([a]); await c.pass(200)
  assert.deepEqual(c.times("a"), [0, 16, 32, 48, 210], "a later change to the cart reads once more")
})

test("no read starts before Retry-After, also not after the draft is added again", async t => {
  const c = cart(t, async () => ({ report: null, retryAfter: "90" }))
  c.reader.want([a]); await c.pass(30)
  c.reader.want([]); await c.pass(30)
  c.reader.want([a, b]); await c.pass(35)
  assert.deepEqual(c.times("a"), [0, 91])
})

test("neither a sync nor another customer shortens Retry-After", async t => {
  let busy = true
  const c = cart(t, async () => busy ? { report: null, retryAfter: "90" } : { report })
  c.reader.want([a]); await c.pass(5); busy = false
  c.reader.want([["a", "a#2"]]); await c.pass(5)
  assert.equal(c.stored["a#2"], null)
  c.reader.close()
  const again = c.open(); again.want([["a", "a#2"]]); await c.pass(100)
  assert.deepEqual(c.times("a"), [0, 91])
  assert.deepEqual(c.stored["a#2"], report)
})

test("a wait learned after the customer was left still counts", async t => {
  let finish
  const c = cart(t, () => new Promise(done => finish = done))
  c.reader.want([a]); await c.pass(1); c.reader.close()
  finish({ report: null, retryAfter: "90" }); await c.pass(1)
  c.open().want([a]); await c.pass(80)
  assert.deepEqual(c.times("a"), [0])
  await c.pass(15)
  assert.deepEqual(c.times("a"), [0, 92])
})

test("a retry survives an early timer, a removed draft and a very long wait", async t => {
  let wait = "90"
  const c = cart(t, async () => ({ report: null, retryAfter: wait }))
  c.reader.want([a]); await c.pass(89); c.reader.want([])
  t.mock.timers.setTime(now + 89_500); c.reader.want([a]); await c.pass(10)
  assert.equal(c.times("a").length, 2)
  const long = 2_147_484, before = Date.now()
  wait = String(long)
  c.reader.close(); const later = c.open(); later.want([b]); await flush()
  t.mock.timers.tick(long * 1000 - 5000); await flush()
  assert.equal(c.times("b").length, 1)
  await c.pass(10)
  assert.equal(c.times("b").length, 2)
  assert.ok(Date.now() - before >= long * 1000)
})

test("a lookup that throws counts as failed", async t => {
  const c = cart(t, () => Promise.reject(new Error("x")))
  c.reader.want([a]); await c.pass(20)
  assert.equal(c.stored["a#1"], null)
  assert.deepEqual(c.times("a"), [0, 16])
})

test("a slow read is never doubled and a removed draft is not retried", async t => {
  let finish
  const c = cart(t, () => new Promise(done => finish = done))
  c.reader.want([a]); await c.pass(200)
  c.reader.want([a]); await flush()
  assert.deepEqual(c.times("a"), [0])
  c.reader.want([]); finish({ report: null }); await c.pass(60)
  assert.deepEqual(c.times("a"), [0])
})

test("an answer is reused for two minutes and gives a later failure its retries back", async t => {
  let good = false
  const c = cart(t, async () => ({ report: good ? report : null }))
  c.reader.want([a]); await c.pass(10); good = true; await c.pass(10)
  assert.deepEqual(c.stored["a#1"], report)
  c.reader.want([a]); await c.pass(100)
  assert.deepEqual(c.times("a"), [0, 16])
  good = false; await c.pass(20); c.reader.want([a]); await c.pass(60)
  assert.deepEqual(c.times("a"), [0, 16, 140, 156, 172, 188])
})

test("closing the cart ends reads and timers and ignores late answers", async t => {
  let finish, aborted
  const c = cart(t, (id, signal) => id === "a" ? Promise.resolve({ report: null }) : new Promise(done => { finish = done; signal.onabort = () => aborted = true }))
  c.reader.want([a, b]); await c.pass(5)
  c.reader.close(); finish({ report }); await c.pass(200)
  assert.ok(aborted && !("b#1" in c.stored))
  assert.deepEqual(c.times("a"), [0])
})

test("Retry-After is read as seconds or a date", () => {
  assert.equal(retryAfterMs("90", now), 90_000)
  assert.equal(retryAfterMs(new Date(now + 60_000).toUTCString(), now), 60_000)
  for (const value of [null, "", "soon", new Date(now - 60_000).toUTCString()]) assert.equal(retryAfterMs(value, now), 0)
})

test("an open cart refreshes once at expiry, then waits for an edit or focus", async t => {
  const c = cart(t, async () => ({ report: { ...report, readAt: new Date(Date.now()).toISOString() } }))
  c.reader.want([a])
  await c.pass(119)
  assert.deepEqual(c.times("a"), [0])
  await c.pass(1)
  assert.deepEqual(c.times("a"), [0, 120])
  assert.equal(c.stored["a#1"].total, 2)
  await c.pass(600)
  assert.deepEqual(c.times("a"), [0, 120])
  assert.equal(c.stored["a#1"], notChecked)
  assert.match(seatNotice(c.stored["a#1"], 1, renewal, Date.now()), /Not checked/)
  c.reader.want([a])
  await flush()
  assert.deepEqual(c.times("a"), [0, 120, 720])
  await c.pass(240)
  c.reader.setVisible(true)
  await flush()
  assert.equal(c.times("a").at(-1), 960)
  c.reader.close()
})

test("a hidden drawer expires without reading and respects the pause when visible again", async t => {
  t.mock.timers.enable({ apis: ["setTimeout", "Date"], now })
  let last, calls = 0
  const pause = { until: 0 }
  const reader = new SeatReader(async () => {
    calls++
    const server = Date.now() - 3600_000
    return { serverDate: new Date(server).toUTCString(), report: { ...report, readAt: new Date(server - 110_000).toISOString() } }
  }, (_, answer) => last = answer, new Map(), pause)
  reader.want([a])
  await flush()
  assert.equal(last.total, 2)
  reader.setVisible(false)
  t.mock.timers.tick(12_000)
  await flush()
  assert.equal(calls, 1)
  assert.equal(last, notChecked)
  pause.until = now + 20_000
  reader.setVisible(true)
  t.mock.timers.tick(7999)
  assert.equal(calls, 1)
  t.mock.timers.tick(1001)
  await flush()
  assert.equal(calls, 2)
  assert.equal(last.total, 2)
  reader.close()
})

test("a stored read is shown with its time and is unknown when old or failed", () => {
  const at = Date.parse("2027-01-10T12:00:00Z")
  const readAt = "2027-01-10T08:00:00Z", expiresAt = "2027-01-10T23:00:00Z"
  const cancel = { state: "cancel", readAt, attemptedAt: readAt, expiresAt }
  assert.deepEqual(storedTerm(cancel, at), { state: "cancel", label: "Cancels at term end", note: "Checked 10.01.2027, 09:00" })
  assert.equal(storedTerm(cancel, Date.parse(expiresAt) - 1).label, "Cancels at term end")
  assert.equal(storedTerm(cancel, Date.parse(expiresAt)).label, "Unknown")
  // Without an expiry from the server nothing is claimed.
  assert.equal(storedTerm({ state: "cancel", readAt }, at).label, "Unknown")
  assert.deepEqual(storedTerm({ state: "unknown", readAt, failedAt: "2027-01-10T10:00:00Z" }, at),
    { state: "unknown", label: "Unknown", note: "Could not be read 10.01.2027, 11:00" })
  assert.equal(storedTerm({ state: "unknown" }, at).note, "")
  assert.equal(storedTerm(undefined, at), null)
})

test("the newest of the stored and the live reading is shown, a failed attempt like a value", () => {
  const at = Date.parse("2027-01-10T12:00:00Z")
  const term = (state, attemptedAt) => ({ state, attemptedAt, expiresAt: "2027-01-12T00:00:00Z" })
  // The seat time of a report says nothing about its end of term.
  const live = { readAt: "2027-01-10T07:00:00Z", endOfTerm: term("renew", "2027-01-10T11:00:00Z"), reported: false, total: null, windows: [] }
  const older = term("cancel", "2027-01-10T08:00:00Z")
  const failed = { state: "unknown", attemptedAt: "2027-01-10T11:30:00Z", failedAt: "2027-01-10T11:30:00Z" }
  assert.equal(shownTerm(at, older, undefined, live).label, "Renews")
  assert.equal(shownTerm(at, term("cancel", "2027-01-10T11:30:00Z"), undefined, live).label, "Cancels at term end")
  assert.equal(shownTerm(at, failed, undefined, live).label, "Unknown")
  assert.equal(shownTerm(at, older, failed, live).label, "Unknown")
  assert.equal(shownTerm(at, older, failed, notChecked).label, "Unknown")
  assert.equal(shownTerm(at, undefined, undefined, notChecked), null)
})
