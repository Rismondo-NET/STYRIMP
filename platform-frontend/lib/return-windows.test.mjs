import assert from "node:assert/strict"
import test from "node:test"
import { storedAttention } from "./overview-attention.ts"
import { partnerSummary } from "./partner-overview.ts"
import { freshSync, matchesReturnWindow, returnWindowFilter } from "./subscription-dates.ts"

const admin = { variant: "admin", roles: ["Partner.Admin"] }
const readAt = "2027-01-02T12:00:00Z"
const licenses = (returnWindows, extra = {}) => ({ licensesSyncEnabled: true, licensesLastSyncSuccessAt: "2027-01-02T10:00:00Z", hasSubscriptions: true,
  waiting: 0, toOrder: 0, suspended: 0, returnWindows, ...extra })
const customer = (id, returnWindows, extra = {}) => ({ id, name: `Customer ${id}`, status: "active", devices: null, licenses: licenses(returnWindows, extra) })
const read = (customers, scope = admin) => storedAttention({ readAt, customers }, scope).items
const windows = items => items.filter(item => /:window/.test(item.id))

test("a window that closes soon names the deadline in Vienna time and promises no seats", () => {
  const [item] = windows(read([customer("a", { syncNeeded: false, count: 1, closing: [{ id: "s1", until: "2027-01-03T13:00:00+00:00" }] })]))
  assert.equal(item.text, "Return window open until 03.01.2027, 14:00 (Vienna). Prepare a change in Subscriptions to see how many seats can be returned. Last synced 02.01.2027, 11:00.")
  assert.ok(item.href.endsWith("&renewal=window"))
  assert.equal(item.action, "Review return windows")
  assert.equal(item.state, "attention")
  assert.doesNotMatch(item.text, /\d+ seats?\b/, "no seat number is promised")
})

test("deadlines are shown in Vienna time across daylight saving and at 23:30 UTC", () => {
  const text = until => windows(read([customer("a", { syncNeeded: false, count: 1, closing: [{ id: "s", until }] })]))[0].text
  assert.match(text("2027-03-27T23:30:00Z"), /until 28\.03\.2027, 00:30 \(Vienna\)/) // the next day in Vienna
  assert.match(text("2027-03-28T23:30:00Z"), /until 29\.03\.2027, 01:30 \(Vienna\)/) // after the clock change
  assert.match(text("2027-10-30T23:30:00Z"), /until 31\.10\.2027, 01:30 \(Vienna\)/)
  assert.match(text("2027-10-31T23:30:00Z"), /until 01\.11\.2027, 00:30 \(Vienna\)/) // after the clock moved back
  assert.match(text("2027-06-14T23:30:00Z"), /until 15\.06\.2027, 01:30 \(Vienna\)/)
})

test("several windows give one alert that names the earliest deadline", () => {
  const closing = [{ id: "b", until: "2027-01-04T09:00:00Z" }, { id: "a", until: "2027-01-03T09:00:00Z" }, { id: "c", until: "2027-01-03T10:00:00Z" }]
  const [item] = windows(read([customer("a", { syncNeeded: false, count: 3, closing })]))
  assert.match(item.text, /^3 return windows close within 48 hours\. The first is open until 03\.01\.2027, 10:00 \(Vienna\)\./)
  assert.equal(item.until, "2027-01-03T09:00:00Z")
  // The silencing key changes when the set of windows or one deadline changes.
  const other = windows(read([customer("a", { syncNeeded: false, count: 3, closing: closing.map(w => w.id === "a" ? { ...w, until: "2027-01-03T09:30:00Z" } : w) })]))[0]
  assert.notEqual(item.id, other.id)
})

test("old data asks for a sync and never shows an open window", () => {
  const items = windows(read([customer("a", { syncNeeded: true, count: 2, closing: [] }, { licensesLastSyncSuccessAt: "2026-12-30T10:00:00Z" })]))
  assert.equal(items.length, 1)
  assert.equal(items[0].text, "Sync needed to check 2 return windows. Licenses were last synced on 30.12.2026, 11:00.")
  assert.doesNotMatch(items[0].text, /open until/)
  assert.ok(items[0].href.endsWith("#sync"))
  assert.equal(windows(read([customer("a", { syncNeeded: true, count: 1, closing: [] }, { licensesLastSyncSuccessAt: null })]))[0].text,
    "Sync needed to check a return window. Licenses have never been synced.")
})

test("nothing is said without a window, for paused or inactive customers, or to anyone but a partner administrator", () => {
  const one = { syncNeeded: false, count: 1, closing: [{ id: "s", until: "2027-01-03T09:00:00Z" }] }
  assert.deepEqual(windows(read([customer("a", null)])), [])
  assert.deepEqual(windows(read([customer("a", { syncNeeded: false, count: 0, closing: [] })])), [])
  assert.deepEqual(windows(read([customer("a", one, { syncPaused: true })])), [])
  assert.deepEqual(windows(read([customer("a", one, { licensesSyncEnabled: false })])), [])
  assert.deepEqual(windows(read([{ ...customer("a", one), status: "suspended" }])), [])
  for (const scope of [{ variant: "admin", roles: ["Partner.DeviceOperator"] }, { variant: "customer", roles: ["Customer.Admin"], customerId: "a" }])
    assert.deepEqual(windows(read([customer("a", one)], scope)), [])
})

test("Overview lists the earliest deadline first, before requests", () => {
  const closing = until => ({ syncNeeded: false, count: 1, closing: [{ id: "s", until }] })
  const customers = [customer("a", closing("2027-01-04T09:00:00Z"), { waiting: 2 }), customer("b", closing("2027-01-03T09:00:00Z")), customer("c", null, { waiting: 1 })]
  const rows = customers.map(({ id, name, status }) => ({ id, name, status, allowedModules: ["licenses"] }))
  const ids = partnerSummary(rows, { readAt, customers }, admin).snapshot.items.map(item => item.id.split(":").slice(0, 2).join(":"))
  assert.deepEqual(ids.slice(0, 2), ["b:window", "a:window"])
  assert.ok(ids.slice(2).every(id => id.includes("requests")))
})

test("the filter in the browser needs a recent sync and an open deadline, and only for active subscriptions", () => {
  const now = Date.parse("2027-01-02T12:00:00Z")
  const item = { status: "active", cancellationAllowedUntilDate: "2027-01-03T09:00:00Z" }
  const synced = "2027-01-02T10:00:00Z"
  assert.equal(matchesReturnWindow(item, now, synced), true)
  assert.equal(matchesReturnWindow({ ...item, cancellationAllowedUntilDate: "2027-01-02T12:00:00Z" }, now, synced), false, "closed at the deadline")
  assert.equal(matchesReturnWindow({ ...item, cancellationAllowedUntilDate: "2027-01-02T12:00:01Z" }, now, synced), true)
  assert.equal(matchesReturnWindow({ ...item, cancellationAllowedUntilDate: "2027-01-02T11:00:00Z" }, now, synced), false)
  assert.equal(matchesReturnWindow({ ...item, cancellationAllowedUntilDate: "2027-06-01T00:00:00Z" }, now, synced), true, "the filter shows every open window")
  assert.equal(matchesReturnWindow({ ...item, cancellationAllowedUntilDate: "bad" }, now, synced), false)
  assert.equal(matchesReturnWindow({ ...item, cancellationAllowedUntilDate: undefined }, now, synced), false)
  for (const status of ["suspended", "deleted", "not_returned", "disabled", undefined]) assert.equal(matchesReturnWindow({ ...item, status }, now, synced), false)
  assert.equal(matchesReturnWindow(item, now, "2026-12-31T11:59:59Z"), false, "synced more than 48 hours ago")
  assert.equal(matchesReturnWindow(item, now, null), false)
  assert.equal(returnWindowFilter.window, "Return window open")
})

test("freshness is 48 hours, inclusive, and never from the future", () => {
  const now = Date.parse("2027-01-04T12:00:00Z")
  assert.equal(freshSync("2027-01-02T12:00:00Z", now), true)
  assert.equal(freshSync("2027-01-02T11:59:59Z", now), false)
  assert.equal(freshSync("2027-01-04T12:00:01Z", now), false)
  assert.equal(freshSync("nonsense", now), false)
  assert.equal(freshSync(undefined, now), false)
})
