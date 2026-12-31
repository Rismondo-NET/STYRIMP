import assert from "node:assert/strict"
import test from "node:test"
import { attentionGroups, liveAttention, storedAttention, windowChanges } from "./overview-attention.ts"
import { buildOverview } from "./overview.ts"
import { partnerSummary } from "./partner-overview.ts"
import { buildLinks } from "./navigation.ts"
import { preferenceId, splitSilenced } from "./silenced-alerts.ts"

const scope = { variant: "admin", roles: ["Partner.Admin"] }
const readAt = "2027-03-28T04:30:00Z"
const sync = "2027-03-27T23:30:00Z"
const row = (id, extra = {}) => ({ id, name: "Same name", status: "active", devices: null,
  licenses: { licensesSyncEnabled: true, licensesLastSyncSuccessAt: sync, licensesLastSyncStatus: "success",
    suspended: 2, suspendedIds: ["a", "b"], hasSubscriptions: true, waiting: 0, toOrder: 0,
    endingKeys: ["m:2027-04-04"], renewingKeys: ["n:2027-04-01"], ...extra } })
const read = (...customers) => storedAttention({ readAt, customers }, scope).items

const closing = (at, count = 1) => ({ syncNeeded: false, syncedAt: at, count,
  closing: Array.from({ length: count }, (_, i) => ({ id: "s" + i, until: `2027-03-28T0${6 + i}:00:00Z` })) })

test("stale, failed, throttled and manual reads retain the same independent conditions and silence keys", () => {
  const hourAgo = "2027-03-28T03:30:00Z"
  const yesterday = "2027-03-27T06:00:00Z"
  const conditions = (at, extra, count = 1) => read(row("a", { licensesLastSyncSuccessAt: at,
    renewingKeys: Array.from({ length: 300 }, (_, i) => `${i}:2027-04-01`), returnWindows: closing(at, count), ...extra }))
  const ids = conditions(hourAgo).map(item => item.id)
  assert.deepEqual(ids.map(id => id.split(":")[1]), ["suspended", "ending", "renewing", "window"])
  for (const [at, extra, cause] of [[yesterday, {}, "old"], [hourAgo, { licensesLastSyncStatus: "failed" }, "failed"],
    [hourAgo, { licensesLastSyncStatus: "throttled" }, "failed"], [yesterday, { licensesSyncEnabled: false }, "off"]]) {
    const items = conditions(at, extra)
    const alert = items.find(item => item.live.kind === "sync")
    assert.equal(alert.id, `a:sync:${cause}:${at}`)
    assert.equal(alert.href, "/msp/customer?customerId=a#sync")
    assert.doesNotMatch(alert.text, /return window/)
    const silence = { [preferenceId(alert.id)]: null }
    const { shown, hidden } = splitSilenced(items, silence)
    assert.equal(hidden.length, 1)
    assert.deepEqual(shown.map(item => item.id), ids)
    assert.ok(shown.every(item => /^Based on data from .* Vienna time, not confirmed since\./.test(item.inventoryNote)))
    const deadline = shown.find(item => item.live.kind === "window")
    assert.equal(deadline.until, "2027-03-28T06:00:00Z")
    assert.match(deadline.text, /28.03.2027, 08:00 Vienna time/)
    assert.equal(attentionGroups(shown)[0].items[0].id, deadline.id)
    silence[preferenceId(deadline.id)] = null
    assert.equal(splitSilenced(items, silence).shown.length, 3)
    const next = splitSilenced(conditions(at, extra, 2), silence).shown
    assert.ok(next.some(item => item.id.startsWith("a:window:2:")))
  }
})

test("manual reads are dated independently of the automatic switch, and an empty inventory does not raise an off warning", () => {
  const at = "2027-03-28T04:29:00Z"
  const manual = row("a", { licensesSyncEnabled: false, licensesLastSyncSuccessAt: at, returnWindows: closing(at) })
  const items = read(manual)
  assert.equal(items.length, 5)
  for (const item of items.filter(item => item.inventoryNote)) {
    assert.match(item.inventoryNote, /28.03.2027, 06:29 Vienna time. Auto-sync is off/)
    assert.doesNotMatch(item.inventoryNote, /not confirmed/)
  }
  for (const last of [null, at, "2027-03-01T04:29:00Z"])
    assert.deepEqual(read(row("a", { licensesSyncEnabled: false, licensesLastSyncSuccessAt: last,
      suspended: 0, suspendedIds: [], hasSubscriptions: false, endingKeys: [], renewingKeys: [] })), [])
})

test("missing and future dates never confirm a window or hide a saved suspension", () => {
  for (const at of [null, "invalid", "2027-03-28T04:30:01Z"]) {
    const customer = row("a", { licensesLastSyncSuccessAt: at, returnWindows: closing(at) })
    for (const viewer of [scope, { variant: "customer", customerId: "a", roles: ["Customer.Viewer"] }]) {
      const items = storedAttention({ readAt, customers: [customer] }, viewer).items
      for (const list of [items, liveAttention(items, Date.parse(readAt) + 60000)]) {
        assert.match(list.find(item => item.id.startsWith("a:suspended:")).inventoryNote, /not checked/)
        assert.ok(!list.some(item => item.live.kind === "window"))
        const warning = list.find(item => item.live.kind === "sync")
        if (at === null && viewer.variant === "customer") assert.equal(warning, undefined)
        else assert.match(warning.text, /not checked/)
      }
    }
  }
})

test("Azure-only first sync is still offered once, including with grouped server figures", () => {
  const customer = row("a", { syncPaused: true, licensesLastSyncSuccessAt: null, hasSubscriptions: false,
    suspended: 0, suspendedIds: [], endingKeys: [], renewingKeys: [] })
  for (const source of [[{ ...customer, allowedModules: ["azure"] }],
    { groups: [{ ids: ["a"], status: "active", devices: false, licenses: true }], failures: [] }]) {
    const { items } = partnerSummary(source, { readAt, customers: [customer] }, scope).snapshot
    assert.deepEqual(items.map(item => item.id), ["a:unsynced"])
    assert.equal(items[0].href, "/msp/customer?customerId=a#sync")
  }
})

test("a missing first sync keeps the combined prompt for devices and licenses, also on the next clock tick", () => {
  const customer = { ...row("a", { licensesLastSyncSuccessAt: null }), devices: { unidentified: 0, syncedAt: null } }
  const { items } = partnerSummary([{ ...customer, allowedModules: ["licenses", "autopilot"] }], { readAt, customers: [customer] }, scope).snapshot
  for (const list of [items, liveAttention(items, Date.parse(readAt) + 60000)]) {
    const prompts = list.filter(item => item.href.endsWith("#sync"))
    assert.deepEqual(prompts.map(item => item.id), ["a:unsynced"])
    assert.match(prompts[0].text, /Devices and Licenses/)
  }
})

test("fresh facts stay dated after six elapsed hours, even across a Vienna clock change", () => {
  for (const [date, stamp] of [[sync, "28.03.2027, 00:30"], ["2027-10-30T23:30:00Z", "31.10.2027, 01:30"]]) {
    const limit = Date.parse(date) + 6 * 3600000
    const customer = row("a", { licensesLastSyncSuccessAt: date })
    const items = storedAttention({ readAt: new Date(limit).toISOString(), customers: [customer] }, scope).items
    assert.equal(items.length, 3)
    assert.ok(items.every(item => item.inventoryNote.includes(stamp + " Vienna time")))
    assert.equal(liveAttention(items, limit).length, 3)
    const old = liveAttention(structuredClone(items), limit + 1)
    assert.equal(old.length, 4)
    assert.equal(old.filter(item => item.inventoryNote?.includes("not confirmed since")).length, 3)
    assert.equal(old.find(item => item.transient).action, "Reload page")
    assert.ok(!old.some(item => item.id.startsWith("a:sync:")))
  }
})

test("customer IDs keep identical names separate and silence changes which group is most urgent", () => {
  const fresh = row("fresh", { waiting: 1 })
  const failed = row("failed", { licensesLastSyncStatus: "failed" })
  const mixed = read(fresh, failed)
  const urgent = mixed.find(item => item.state === "error")
  const duplicate = [...mixed, { ...urgent }]
  const visible = splitSilenced(duplicate, {})
  assert.equal(visible.shown.length, 8)
  const groups = attentionGroups(visible.shown)
  assert.deepEqual(groups.map(group => group.key), ["failed", "fresh"])
  assert.deepEqual(groups[1].items.map(item => item.id.split(":")[1]), ["requests", "suspended", "renewing", "ending"])
  const silenced = { [preferenceId(urgent.id)]: null }
  const split = splitSilenced(duplicate, silenced)
  assert.equal(split.hidden.length, 1)
  assert.deepEqual(attentionGroups(split.shown).map(group => group.key), ["fresh", "failed"])
  const refreshed = read(row("failed", { licensesLastSyncSuccessAt: readAt, suspended: 0, suspendedIds: [], endingKeys: [], renewingKeys: [] }))
  assert.deepEqual(splitSilenced(refreshed, silenced), { shown: [], hidden: [] })
  assert.equal(splitSilenced(read(row("failed", { licensesLastSyncSuccessAt: readAt })), silenced).shown.length, 3)
})

test("active customers keep local orders, old seat checks keep their own date, and inactive customers have no license work", () => {
  const customer = row("a", { waiting: 1, licensesLastSyncStatus: "failed", renewals: { due: 1 },
    differingRequestIds: ["order"], oldestDifferenceAt: "2027-03-26T23:30:00Z" })
  const items = read(customer)
  assert.equal(items.length, 7)
  assert.match(items.find(item => item.id.includes(":verification:")).text, /differed .*27.03.2027, 00:30 Vienna time/)
  assert.match(items.find(item => item.id.includes(":renewal-due:")).inventoryNote, /28.03.2027, 00:30 Vienna time.*not confirmed since/)
  const paused = read(row("a", { syncPaused: true, waiting: 1, returnWindows: closing(sync) }))
  assert.deepEqual(paused.map(item => item.id.split(":")[1]), ["requests", "suspended", "ending", "renewing", "window"])
  assert.ok(paused.slice(1).every(item => item.inventoryNote.includes("28.03.2027, 00:30")))
  for (const status of ["suspended", "ended"])
    assert.deepEqual(read({ ...customer, status }).map(item => item.action), ["Review customer", "Review suspended subscriptions"])
  const operator = storedAttention({ readAt, customers: [{ ...customer, devices: { unidentified: 1 }, oldestPendingAt: readAt }],
    updateVersion: "1.0.0" }, { ...scope, roles: ["Partner.DeviceOperator"] })
  assert.deepEqual(operator.items.map(item => item.action), ["Review devices"])
})

test("scoped partner Overview uses the same inventory as the bell, including on an empty or failed read", () => {
  const input = { audience: "partner", partnerAdmin: true, scopeId: "a", customerStatus: "active", licensesEnabled: true,
    readAt, links: buildLinks({ ...scope, customerId: "a" }), licenseSync: { licensesSyncEnabled: true, licensesLastSyncSuccessAt: sync },
    subscriptions: { data: [{ status: "suspended", partnerCenterSubscriptionId: "obsolete" }] }, requests: { data: [] },
    autopilotEnabled: false, devices: { data: null } }
  const customer = row("a")
  const page = alertLicenses => buildOverview({ ...input, alertLicenses }).attention
  assert.deepEqual(page(customer.licenses).map(item => item.id), read(customer).map(item => item.id))
  assert.deepEqual(page({ ...customer.licenses, suspended: 0, endingKeys: [], renewingKeys: [] }), [])
  const partial = page(null)
  assert.match(partial.find(item => item.transient).text, /could not be loaded/)
  assert.ok(partial.some(item => item.id.startsWith("a:suspended:")))
})

test("partner seat figures state the age of their source and future dates never appear as a successful sync", () => {
  const overview = at => buildOverview({ audience: "partner", partnerAdmin: true, readAt, licensesEnabled: true,
    links: buildLinks(scope), devices: { data: null }, autopilotEnabled: false, requests: { data: [] },
    subscriptions: { data: [{ status: "active", quantity: 5 }] },
    licenseSync: { licensesSyncEnabled: true, licensesLastSyncSuccessAt: at, licensesLastSyncStatus: "success" } })
  const seats = at => overview(at).standing.find(item => item.topic === "Licenses")
  assert.match(seats(sync).proof, /Synced 28.03.2027, 00:30 Vienna time/)
  assert.match(seats("2027-03-26T23:30:00Z").proof, /Based on data from 27.03.2027, 00:30 Vienna time/)
  assert.match(seats("2027-04-01T10:00:00Z").proof, /Inventory not checked/)
  assert.equal(overview("2027-04-01T10:00:00Z").licensesAsOf, null)
})

test("duplicate identifiers cannot silence a transient failure or count the same alert twice", () => {
  const item = read(row("a", { licensesLastSyncStatus: "failed" })).find(item => item.state === "error")
  const error = { ...item, transient: true }
  for (const duplicates of [[item, error], [error, item]])
    assert.deepEqual(splitSilenced(duplicates, { [preferenceId(item.id)]: null }), { shown: [error], hidden: [] })
})

test("an old recorded deadline keeps its ID and priority until it passes, even with no Licenses permission or Auto-sync off", () => {
  const at = "2027-03-20T03:30:00Z"
  const fresh = read(row("a", { returnWindows: closing(sync) })).find(item => item.live.kind === "window")
  for (const extra of [{}, { syncPaused: true }, { licensesSyncEnabled: false }]) {
    const items = read(row("a", { ...extra, licensesLastSyncSuccessAt: at, returnWindows: closing(at) }))
    const deadline = attentionGroups(items)[0].items[0]
    assert.equal(deadline.id, fresh.id)
    assert.match(deadline.text, /Recorded return deadline 28.03.2027, 08:00 Vienna time/)
    assert.match(deadline.text, /Sync licenses before/)
    assert.doesNotMatch(deadline.text, /open until|seats can be returned/)
    assert.match(deadline.inventoryNote, /20.03.2027, 04:30 Vienna time, not confirmed since/)
    assert.match(deadline.href, /customerId=a#sync$/)
    assert.ok(!liveAttention(items, Date.parse(deadline.until)).some(item => item.live?.kind === "window"))
    if (extra.licensesSyncEnabled === false)
      assert.equal(items.find(item => item.live.kind === "sync").id, "a:sync:off:" + at)
  }
})

test("an unchecked deadline does not change a silenced Auto-sync off warning", () => {
  const at = "2027-03-30T03:30:00Z"
  const items = read(row("a", { licensesSyncEnabled: false, licensesLastSyncSuccessAt: at,
    returnWindows: { syncNeeded: true, count: 1, syncedAt: at, closing: [] } }))
  const split = splitSilenced(items, { [preferenceId("a:sync:off:" + at)]: null })
  assert.equal(split.hidden.length, 1)
  assert.ok(!split.shown.some(item => item.live.kind === "sync"))
})

test("silencing a failed first license sync keeps the never-synced prompt visible", () => {
  const customer = row("a", { licensesLastSyncSuccessAt: null, licensesLastSyncStatus: "failed",
    hasSubscriptions: false, suspended: 0, suspendedIds: [], endingKeys: [], renewingKeys: [] })
  const { items } = partnerSummary([{ ...customer, allowedModules: ["licenses"] }], { readAt, customers: [customer] }, scope).snapshot
  const failure = items.find(item => item.state === "error")
  const visible = splitSilenced(items, { [preferenceId(failure.id)]: null }).shown
  assert.deepEqual(visible.map(item => item.id), ["a:unsynced"])
  assert.equal(visible[0].text, "No saved sync for Licenses.")
  assert.ok(visible[0].transient)
})

test("scoped Overview names suspended products only from the same subscription IDs", () => {
  const input = { audience: "partner", partnerAdmin: true, scopeId: "a", customerStatus: "active", licensesEnabled: true,
    readAt, links: buildLinks({ ...scope, customerId: "a" }), requests: { data: [] }, autopilotEnabled: false, devices: { data: null },
    subscriptions: { data: ["obsolete", "a", "b"].map(id => ({ status: "suspended", partnerCenterSubscriptionId: id, friendlyName: "Product " + id })) } }
  const alert = buildOverview({ ...input, alertLicenses: row("a").licenses }).attention.find(item => item.id.startsWith("a:suspended:"))
  assert.match(alert.text, /Product a, Product b/)
  assert.doesNotMatch(alert.text, /obsolete/)
})

test("the portal keeps suspended products without exposing automatic sync settings or a first-read prompt", () => {
  const portal = { variant: "customer", customerId: "a", roles: ["Customer.Viewer"] }
  const alerts = extra => storedAttention({ readAt, customers: [row("a", extra)] }, portal).items
  const off = alerts({ licensesSyncEnabled: false })
  assert.ok(off.some(item => item.id.startsWith("a:suspended:")))
  for (const item of off) assert.doesNotMatch(item.text + item.inventoryNote, /auto.?sync|automatic sync/i)
  const first = licensesLastSyncStatus => alerts({ licensesLastSyncSuccessAt: null, licensesLastSyncStatus, suspended: 0,
    suspendedIds: [], hasSubscriptions: false, endingKeys: [], renewingKeys: [] })
  assert.deepEqual(first(null), [])
  const [failed, ...rest] = first("failed")
  assert.equal(rest.length, 0)
  assert.equal(failed.id, "a:sync:failed:")
  assert.equal(failed.text, "License inventory not checked. Subscriptions may be missing here.")
})

test("device operators retain customer status in both the bell and scoped Overview without license details", () => {
  const operator = { ...scope, roles: ["Partner.DeviceOperator"] }
  const customer = { ...row("a"), status: "suspended" }
  const bell = storedAttention({ readAt, customers: [customer] }, operator).items
  const page = buildOverview({ audience: "partner", scopeId: "a", customerStatus: customer.status, links: buildLinks(operator),
    views: { licenses: false, devices: true }, licensesEnabled: true, alertLicenses: customer.licenses, readAt,
    autopilotEnabled: false, devices: { data: null }, subscriptions: { data: [] }, requests: { data: [] } })
  for (const list of [bell, page.attention]) {
    assert.equal(list.length, 1)
    assert.match(list[0].id, /status:suspended$/)
    assert.doesNotMatch(JSON.stringify(list), /license|cost|seat/i)
  }
})

test("pre-existing silences for a sync with undated windows cover only the sync after upgrade", () => {
  const at = "2027-03-20T03:30:00Z"
  for (const [status, cause] of [["success", "old"], ["failed", "failed"]]) {
    const items = read(row("a", { licensesLastSyncSuccessAt: at, licensesLastSyncStatus: status, returnWindows: closing(at) }))
    const id = "a:sync:" + cause + ":" + at + ":windows"
    const split = splitSilenced(items, { [preferenceId(id)]: null })
    assert.deepEqual(split.hidden.map(item => item.id), [id])
    assert.doesNotMatch(split.hidden[0].text, /return window/)
    assert.equal(split.shown.filter(item => item.live.kind === "window").length, 1)
  }
})

test("due subscriptions name what was read, its age and what is still unknown", () => {
  const due = extra => Object.fromEntries(read(row("a", { suspended: 0, suspendedIds: [], renewingKeys: [], ...extra }))
    .map(item => [item.id.split(":")[1], item]))
  const keys = ["m:2027-04-04", "o:2027-04-05"]
  const cancel = { key: keys[0], termDay: "2027-04-04", state: "cancel", readAt: "2027-03-27T06:00:00Z", attemptedAt: "2027-03-27T06:00:00Z", expiresAt: "2027-03-29T06:00:00Z" }
  const some = due({ endingKeys: keys, termEnds: [cancel] }).ending
  assert.match(some.text, /auto-renew off\. Check what happens at term end\. End of term: Cancels at term end \(1\), Unknown \(1\)\. Checked 27\.03\.2027, 07:00 Vienna time\.$/)
  const all = due({ endingKeys: [keys[0]], termEnds: [cancel] }).ending
  assert.match(all.text, /with auto-renew off\. End of term: Cancels at term end\. Checked /)
  // The id stays the same, so a silenced alert does not return with a new reading.
  assert.equal(all.id, due({ endingKeys: [keys[0]] }).ending.id)
  assert.match(due({ renewingKeys: [keys[1]], endingKeys: [], termEnds: [] }).renewing.text, /auto-renew on\. End of term: Unknown\.$/)
  // Without the field, for customers, nothing is added.
  assert.doesNotMatch(due({ endingKeys: keys }).ending.text, /End of term/)
})

test("an open page stops naming what was read at the instant the server gave", () => {
  const key = "m:2027-04-04", expiresAt = "2027-03-27T22:00:00Z"
  const items = read(row("a", { suspended: 0, suspendedIds: [], renewingKeys: [], endingKeys: [key],
    termEnds: [{ key, termDay: "2027-04-04", state: "cancel", readAt: "2027-03-27T06:00:00Z", attemptedAt: "2027-03-27T06:00:00Z", expiresAt }] }))
  const over = Date.parse(expiresAt)
  assert.ok(windowChanges(items).includes(over), "no look at the end of the value")
  const ending = now => liveAttention(items, now).find(item => item.id.split(":")[1] === "ending")
  assert.match(ending(over - 1).text, /with auto-renew off\. End of term: Cancels at term end\./)
  assert.match(ending(over).text, /auto-renew off\. Check what happens at term end\. End of term: Unknown\.$/)
  assert.equal(ending(over).id, ending(over - 1).id)
})
