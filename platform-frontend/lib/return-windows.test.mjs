import assert from "node:assert/strict"
import test from "node:test"
import { liveAttention, storedAttention, windowChanges, windowText } from "./overview-attention.ts"
import { buildOverview } from "./overview.ts"
import { partnerSummary } from "./partner-overview.ts"
import { cancellationLabel, freshSync, matchesReturnWindow, returnWindowFilter, returnWindowView } from "./subscription-dates.ts"

const admin = { variant: "admin", roles: ["Partner.Admin"] }
const readAt = "2027-01-02T12:00:00Z"
const synced = "2027-01-02T10:00:00Z"
const hours = (h, from = Date.parse(readAt)) => new Date(from + h * 3_600_000).toISOString()
const win = (id, until, name = id) => ({ id, until, name })
const open = (...closing) => ({ syncNeeded: false, count: closing.length, closing, syncedAt: synced })
const licenses = (returnWindows, extra = {}) => ({ licensesSyncEnabled: true, licensesLastSyncSuccessAt: synced, hasSubscriptions: true,
  waiting: 0, toOrder: 0, suspended: 0, returnWindows, ...extra })
const customer = (id, returnWindows, extra = {}) => ({ id, name: `Customer ${id}`, status: "active", devices: null, licenses: licenses(returnWindows, extra) })
const read = (customers, scope = admin) => storedAttention({ readAt, customers }, scope).items
const windows = items => items.filter(item => /:window:/.test(item.id))
const syncAlerts = items => items.filter(item => /:sync:/.test(item.id))

test("a window that closes soon names the subscription and the deadline in Vienna time and promises no seats", () => {
  const [item] = windows(read([customer("a", open(win("s1", "2027-01-03T13:00:00+00:00", "Business Standard")))]))
  assert.equal(item.text, "Return window open until 03.01.2027, 14:00 Vienna time: Business Standard. Prepare a change in Subscriptions to see how many seats can be returned. Last synced 02.01.2027, 11:00.")
  assert.ok(item.href.endsWith("&renewal=window"))
  assert.equal(item.action, "Review return windows")
  assert.doesNotMatch(item.text, /\d+ seats?\b/, "no seat number is promised")
})

test("deadlines are shown in Vienna time across daylight saving and at 23:30 UTC", () => {
  const text = until => windows(read([customer("a", open(win("s", until)))]))[0].text
  assert.match(text("2027-03-27T23:30:00Z"), /until 28\.03\.2027, 00:30 Vienna time/) // the next day in Vienna
  assert.match(text("2027-03-28T23:30:00Z"), /until 29\.03\.2027, 01:30 Vienna time/) // after the clock change
  assert.match(text("2027-10-30T23:30:00Z"), /until 31\.10\.2027, 01:30 Vienna time/)
  assert.match(text("2027-10-31T23:30:00Z"), /until 01\.11\.2027, 00:30 Vienna time/) // after the clock moved back
})

test("at most three subscriptions are named, then the rest is counted, earliest deadline first", () => {
  const closing = [win("e", hours(40), "E"), win("b", hours(4), "B"), win("a", hours(3), "A"), win("d", hours(30), "D"), win("c", hours(5), "C")]
  const [item] = windows(read([customer("a", open(...closing))]))
  assert.match(item.text, /^5 return windows close within 48 hours: A until 02\.01\.2027, 16:00 Vienna time; B until 02\.01\.2027, 17:00 Vienna time; C until 02\.01\.2027, 18:00 Vienna time and 2 more\./)
  assert.equal(item.until, hours(3))
  assert.doesNotMatch(item.text, /D until|E until/)
  const three = windowText([win("a", hours(3), "A"), win("b", hours(4), "B"), win("c", hours(5), "C")])
  assert.match(three, /^3 return windows close within 48 hours: A until [^;]*; B until [^;]*; C until [^;]*\. Prepare/)
  assert.doesNotMatch(three, /more/)
})

test("windows that cannot be checked join the sync alert of the customer, which keeps its severity and the count", () => {
  const stale = { syncNeeded: true, count: 3, closing: [], syncedAt: "2026-12-30T10:00:00Z" }
  for (const [status, state] of [["failed", "error"], ["success", "attention"]]) {
    const items = read([customer("a", stale, { licensesLastSyncSuccessAt: "2026-12-30T10:00:00Z", licensesLastSyncStatus: status })])
    assert.equal(windows(items).length, 0, "no second alert")
    assert.equal(syncAlerts(items).length, 1)
    assert.equal(syncAlerts(items)[0].state, state)
    assert.match(syncAlerts(items)[0].text, /Licenses were last synced on 30\.12\.2026, 11:00\..* Sync needed to check up to 3 return windows\.$/)
    assert.doesNotMatch(syncAlerts(items)[0].text, /open until/)
  }
  assert.match(read([customer("a", { ...stale, count: 1 }, { licensesLastSyncSuccessAt: "2026-12-30T10:00:00Z" })]).find(i => /:sync:/.test(i.id)).text, /check up to 1 return window\.$/)
  // The windows change the identity, so an older silence does not hide them.
  const [withWindows] = syncAlerts(read([customer("a", stale, { licensesLastSyncSuccessAt: "2026-12-30T10:00:00Z" })]))
  const [without] = syncAlerts(read([customer("a", null, { licensesLastSyncSuccessAt: "2026-12-30T10:00:00Z" })]))
  assert.notEqual(withWindows.id, without.id)
})

test("nothing is said without a window, for paused or inactive customers, or to anyone but a partner administrator", () => {
  const one = open(win("s", "2027-01-03T09:00:00Z"))
  assert.deepEqual(windows(read([customer("a", null)])), [])
  assert.deepEqual(windows(read([customer("a", { syncNeeded: false, count: 0, closing: [] })])), [])
  assert.deepEqual(windows(read([customer("a", one, { syncPaused: true })])), [])
  assert.deepEqual(windows(read([customer("a", one, { licensesSyncEnabled: false })])), [])
  assert.deepEqual(windows(read([{ ...customer("a", one), status: "suspended" }])), [])
  for (const scope of [{ variant: "admin", roles: ["Partner.DeviceOperator"] }, { variant: "customer", roles: ["Customer.Admin"], customerId: "a" }])
    assert.deepEqual(windows(read([customer("a", one)], scope)), [])
})

test("Overview of all customers lists the earliest deadline first, before requests", () => {
  const closing = until => open(win("s", until))
  const customers = [customer("a", closing(hours(20)), { waiting: 2 }), customer("b", closing(hours(3))), customer("c", null, { waiting: 1 })]
  const rows = customers.map(({ id, name, status }) => ({ id, name, status, allowedModules: ["licenses"] }))
  const ids = partnerSummary(rows, { readAt, customers }, admin).snapshot.items.map(item => item.id.split(":").slice(0, 2).join(":"))
  assert.deepEqual(ids.slice(0, 2), ["b:window", "a:window"])
  assert.ok(ids.slice(2).every(id => id.includes("requests")))
})

test("Overview of one customer lists the same windows, and its bell gets them", () => {
  const links = { licenses: "/l", subscriptions: "/s?x=1", orders: "/o", devices: "/d", registerDevice: "/r", customer: "/c" }
  const input = (returnWindows, extra = {}) => ({ audience: "partner", partnerAdmin: true, readAt, licensesEnabled: true, azureEnabled: true, canRequest: true, canOrder: true, canRegisterDevices: false,
    customerStatus: "active", licenseSync: { licensesSyncEnabled: true, licensesLastSyncSuccessAt: synced, licensesLastSyncStatus: "success" },
    devices: { data: null, error: null }, subscriptions: { data: [], error: null }, requests: { data: [], error: null }, links, returnWindows, ...extra })
  const { attention } = buildOverview(input({ ...open(win("s", hours(5), "Business Standard")), readAt }))
  const [item] = attention.filter(i => i.id.startsWith("window:"))
  assert.match(item.text, /^Return window open until 02\.01\.2027, 18:00 Vienna time: Business Standard\./)
  assert.equal(item.href, "/s?x=1&renewal=window")
  assert.equal(item.live.kind, "window")
  // The id names the customer, as in the other lists, and keeps it when the alerts are built again.
  const scoped = buildOverview(input({ ...open(win("s", hours(5)), win("t", hours(6))), readAt }, { scopeId: "acme" })).attention.filter(i => i.live)
  assert.deepEqual(scoped.map(i => i.id), storedAttention({ readAt, customers: [customer("acme", open(win("s", hours(5)), win("t", hours(6))))] }, admin).items.filter(i => i.live).map(i => i.id))
  for (const passed of [0, 4 * 3_600_000]) assert.match(liveAttention(scoped, Date.parse(readAt) + passed)[0].id, /^acme:window:/)
  // Without the summary, or for anyone else, there is no claim.
  assert.equal(buildOverview(input(null)).attention.some(i => i.id.startsWith("window:")), false)
  assert.equal(buildOverview(input(open(win("s", hours(5))), { partnerAdmin: false })).attention.some(i => i.id.startsWith("window:")), false)
  const old = buildOverview(input({ syncNeeded: true, count: 2, closing: [], syncedAt: "2026-12-30T10:00:00Z" }, { licenseSync: { licensesSyncEnabled: true, licensesLastSyncSuccessAt: "2026-12-30T10:00:00Z", licensesLastSyncStatus: "success" } })).attention
  assert.equal(old.filter(i => i.id.startsWith("window:")).length, 0)
  assert.equal(old.filter(i => i.id.startsWith("sync:")).length, 1)
  assert.match(old.find(i => i.id.startsWith("sync:")).text, /check up to 2 return windows\.$/)
})

test("alerts are built again from the snapshot as time passes, with the same function as on load", () => {
  const stale = { syncNeeded: true, count: 3, closing: [], syncedAt: "2026-12-30T10:00:00Z" }
  const customers = [customer("a", open(win("a", hours(2), "A"), win("b", hours(30), "B"), win("c", hours(48), "C"))),
    customer("b", open(win("d", hours(3), "D"))), customer("c", null, { waiting: 1 }),
    customer("d", open(win("e", hours(1))), { licensesLastSyncStatus: "failed" })]
  const rows = customers.map(({ id, name, status }) => ({ id, name, status, allowedModules: ["licenses"] }))
  const items = partnerSummary(rows, { readAt, customers }, admin).snapshot.items
  const at = ms => Date.parse(readAt) + ms
  const ids = list => list.map(item => item.id.split(":").slice(0, 2).join(":"))
  assert.deepEqual(ids(items).slice(0, 3), ["d:sync", "a:window", "b:window"], "errors first, then the windows by deadline")
  // Nothing has passed: the same alerts.
  assert.deepEqual(liveAttention(items, at(0)).map(item => item.id), items.map(item => item.id))
  // Exactly at a deadline the window is closed, and the other windows of the customer stay in one alert.
  const afterFirst = liveAttention(items, at(2 * 3_600_000))
  const first = afterFirst.find(item => item.id.startsWith("a:window"))
  assert.match(first.text, /^2 return windows close within 48 hours: B until .*; C until /)
  assert.equal(first.until, hours(30))
  assert.notEqual(first.id, items.find(item => item.id.startsWith("a:window")).id, "the set of windows changed, so a silence does not hide it")
  // Earliest deadline first across customers, after the change as on load.
  assert.deepEqual(afterFirst.filter(item => item.live?.kind === "window").map(item => item.customer), ["Customer b", "Customer a"])
  assert.deepEqual(liveAttention(items, at(3 * 3_600_000)).filter(item => item.live?.kind === "window").map(item => item.customer), ["Customer a"])
  assert.equal(liveAttention(items, at(48 * 3_600_000)).some(item => item.live?.kind === "window"), false)
  // After six hours the windows join the one alert about the sync, which keeps its severity.
  const limit = Date.parse(synced) + 6 * 3_600_000
  assert.deepEqual(liveAttention(items, limit).filter(item => item.live?.kind === "window").map(item => item.customer), ["Customer a"], "still current at the limit, the other customer's window has closed")
  const old = liveAttention(items, limit + 1)
  assert.equal(old.filter(item => item.live?.kind === "window").length, 0)
  assert.equal(old.filter(item => item.id.startsWith("a:sync:")).length, 1, "one alert about the sync")
  assert.equal(old.find(item => item.id.startsWith("d:sync:")).state, "error")
  assert.equal(old.find(item => item.id.startsWith("a:sync:")).state, "attention")
  assert.match(old.find(item => item.id.startsWith("a:sync:")).text, /Sync needed to check up to 2 return windows\.$/)
  assert.doesNotMatch(old.find(item => item.id.startsWith("b:sync:old")).text, /return window/, "all its windows have closed, so there is nothing to check")
  assert.doesNotMatch(old.map(item => item.text).join(" "), /open until|close within/)
  // A reload at that time gives the same alerts and the same ids.
  const reloaded = storedAttention({ readAt: new Date(limit + 1).toISOString(), customers: [customer("a", { ...stale, count: 2, syncedAt: synced })] }, admin).items
  assert.deepEqual(old.filter(item => item.customer === "Customer a").map(item => [item.id, item.state, item.action, item.href]).sort(),
    reloaded.map(item => [item.id, item.state, item.action, item.href]).sort())
  // The other alerts are not touched.
  assert.equal(old.find(item => item.id.startsWith("c:requests")).text, items.find(item => item.id.startsWith("c:requests")).text)
})

test("the id of a window alert follows the set of windows and their deadlines, not the names", () => {
  const id = (returnWindows, extra) => windows(read([customer("a", returnWindows, extra)]))[0]?.id
  const base = id(open(win("s", hours(5), "One"), win("t", hours(6), "Two")))
  assert.equal(id(open(win("s", hours(5), "Renamed"), win("t", hours(6), "Two"))), base, "a name change keeps the silence")
  assert.notEqual(id(open(win("s", hours(5)))), base, "fewer windows")
  assert.notEqual(id(open(win("s", hours(5)), win("t", hours(7)))), base, "another deadline")
  assert.notEqual(id(open(win("s", hours(5)), win("u", hours(6)))), base, "another subscription")
  const sync = returnWindows => syncAlerts(read([customer("a", returnWindows, { licensesSyncEnabled: true, licensesLastSyncStatus: "failed" })]))[0].id
  const stale = { syncNeeded: true, count: 2, closing: [], syncedAt: synced }
  assert.notEqual(sync(stale), sync(null), "a sync alert that now holds windows is a different alert")
  assert.equal(sync({ ...stale, count: 5 }), sync(stale), "the count in the text does not change the id")
})

test("a single customer's alerts are rebuilt the same way", () => {
  const links = { licenses: "/l", subscriptions: "/s?x=1", orders: "/o", devices: "/d", registerDevice: "/r", customer: "/c" }
  const { attention } = buildOverview({ audience: "partner", partnerAdmin: true, readAt, licensesEnabled: true, azureEnabled: true, canRequest: true, canOrder: true, canRegisterDevices: false,
    customerStatus: "active", licenseSync: { licensesSyncEnabled: true, licensesLastSyncSuccessAt: synced, licensesLastSyncStatus: "success" },
    devices: { data: null, error: null }, subscriptions: { data: [], error: null }, requests: { data: [], error: null }, links,
    returnWindows: { ...open(win("a", hours(2), "A"), win("b", hours(5), "B")), readAt } })
  const later = liveAttention(attention, Date.parse(readAt) + 3 * 3_600_000)
  assert.match(later.find(item => item.id.startsWith("window:")).text, /^Return window open until 02\.01\.2027, 18:00 Vienna time: B\./)
  assert.equal(later.find(item => item.id.startsWith("window:")).id, `window:1:b@${hours(5)}`)
})

test("the instants at which alerts change by themselves are the deadlines and the end of 6 hours after the sync", () => {
  const items = windows(read([customer("a", open(win("a", hours(2)), win("b", hours(30))))]))
  assert.deepEqual(windowChanges([...items, { id: "x", state: "attention", text: "t", href: "/", action: "a" }]).sort((a, b) => a - b),
    [Date.parse(hours(2)), Date.parse(hours(30)), Date.parse(synced) + 6 * 3_600_000 + 1].sort((a, b) => a - b))
  assert.deepEqual(windowChanges([{ id: "x", state: "attention", text: "t", href: "/", action: "a" }]), [])
})

test("the filter in the browser needs a recent sync and an open deadline, and only for active subscriptions", () => {
  const now = Date.parse(readAt)
  const item = { status: "active", cancellationAllowedUntilDate: hours(21) }
  assert.equal(matchesReturnWindow(item, now, synced), true)
  assert.equal(matchesReturnWindow({ ...item, cancellationAllowedUntilDate: readAt }, now, synced), false, "closed at the deadline")
  assert.equal(matchesReturnWindow({ ...item, cancellationAllowedUntilDate: "2027-01-02T12:00:01Z" }, now, synced), true)
  assert.equal(matchesReturnWindow({ ...item, cancellationAllowedUntilDate: "2027-06-01T00:00:00Z" }, now, synced), true, "the filter shows every open window")
  assert.equal(matchesReturnWindow({ ...item, cancellationAllowedUntilDate: "bad" }, now, synced), false)
  assert.equal(matchesReturnWindow({ ...item, cancellationAllowedUntilDate: undefined }, now, synced), false)
  for (const status of ["suspended", "deleted", "not_returned", "disabled", undefined]) assert.equal(matchesReturnWindow({ ...item, status }, now, synced), false)
  assert.equal(matchesReturnWindow(item, now, "2026-12-31T11:59:59Z"), false, "synced more than 48 hours ago")
  assert.equal(matchesReturnWindow(item, now, null), false)
  assert.equal(returnWindowFilter.window, "Return window open")
})

test("rows on screen stop being open at their deadline and at the age limit, also when the refresh failed", () => {
  const rows = [{ id: "a", status: "active", cancellationAllowedUntilDate: hours(2) }, { id: "b", status: "active", cancellationAllowedUntilDate: hours(30) }]
  const now = Date.parse(readAt)
  const answer = { syncNeeded: false, syncedAt: synced }
  const view = (ms, given = answer) => returnWindowView(rows, given, now + ms)
  assert.deepEqual(view(0).rows.map(r => r.id), ["a", "b"])
  // The last answer stays on screen when the next read fails. The server's clock alone ends what it claims.
  assert.deepEqual(view(2 * 3_600_000 - 1).rows.map(r => r.id), ["a", "b"])
  assert.deepEqual(view(2 * 3_600_000).rows.map(r => r.id), ["b"])
  assert.deepEqual(view(30 * 3_600_000).rows, [])
  const limit = Date.parse(synced) + 48 * 3_600_000 - now
  assert.equal(view(limit).syncNeeded, false)
  const rowsLater = [{ id: "z", status: "active", cancellationAllowedUntilDate: hours(100) }]
  assert.deepEqual(returnWindowView(rowsLater, answer, now + limit).rows.map(r => r.id), ["z"])
  assert.deepEqual(returnWindowView(rowsLater, answer, now + limit + 1), { syncNeeded: true, syncedAt: synced, rows: [] })
  // An answer that says "sync needed" lists nothing, and so does a missing sync.
  assert.deepEqual(view(0, { syncNeeded: true, syncedAt: synced }).rows, [])
  assert.deepEqual(view(0, { syncNeeded: false, syncedAt: null }), { syncNeeded: true, syncedAt: null, rows: [] })
})

test("a cancellation deadline is open until its time", () => {
  const item = { status: "active", lastSeenAt: synced, cancellationAllowedUntilDate: hours(2), termEnd: hours(500) }
  const now = Date.parse(readAt)
  assert.match(cancellationLabel(item, now), /^Can be cancelled until 02\.01\.2027, 15:00$/)
  assert.equal(cancellationLabel(item, now + 2 * 3_600_000), "Cancellation period ended", "at the deadline")
  assert.equal(cancellationLabel({ ...item, cancellationAllowedUntilDate: undefined }, now), "Cancellation deadline unknown")
})

test("freshness is 48 hours, inclusive, and a small clock difference is not a stale sync", () => {
  const now = Date.parse("2027-01-04T12:00:00Z")
  assert.equal(freshSync("2027-01-02T12:00:00Z", now), true)
  assert.equal(freshSync("2027-01-02T11:59:59Z", now), false)
  assert.equal(freshSync("2027-01-04T12:00:01Z", now), true)
  assert.equal(freshSync("nonsense", now), false)
  assert.equal(freshSync(undefined, now), false)
})
