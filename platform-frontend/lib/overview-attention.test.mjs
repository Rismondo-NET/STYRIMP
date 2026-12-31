import assert from "node:assert/strict"
import test from "node:test"
import { attentionGroups, liveAttention, storedAttention } from "./overview-attention.ts"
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

test("one failed, missing, old or future inventory supersedes all subscription warnings for its customer", () => {
  for (const [at, result] of [[null, "success"], ["invalid", "success"], ["2027-03-28T04:30:01Z", "success"],
    ["2027-03-27T22:29:59Z", "success"], [sync, "failed"]]) {
    const customer = row("bad", { licensesLastSyncSuccessAt: at, licensesLastSyncStatus: result,
      renewingKeys: Array.from({ length: 300 }, (_, i) => `${i}:2027-04-01`) })
    const summary = partnerSummary([{ ...customer, allowedModules: ["licenses"] }], { readAt, customers: [customer] }, scope)
    const items = summary.snapshot.items
    assert.equal(items.length, 1)
    assert.equal(items[0].href, "/msp/customer?customerId=bad#sync")
    assert.equal(items[0].state, result === "failed" ? "error" : "attention")
    assert.doesNotMatch(items[0].text, /suspended|due within|Invalid Date/)
    if (!(Date.parse(at) <= Date.parse(readAt))) {
      assert.match(items[0].text, /not checked/)
      assert.match(liveAttention(items, Date.parse(readAt) + 60000)[0].text, /not checked/)
    }
  }
})

test("fresh facts expire together at six elapsed hours, even across a Vienna clock change", () => {
  for (const [date, stamp] of [[sync, "28.03.2027, 00:30"], ["2027-10-30T23:30:00Z", "31.10.2027, 01:30"]]) {
    const limit = Date.parse(date) + 6 * 3600000
    const customer = row("a", { licensesLastSyncSuccessAt: date })
    const items = storedAttention({ readAt: new Date(limit).toISOString(), customers: [customer] }, scope).items
    assert.equal(items.length, 3)
    assert.ok(items.every(item => item.inventoryNote.includes(stamp + " Vienna time")))
    assert.equal(liveAttention(items, limit).length, 3)
    const old = liveAttention(structuredClone(items), limit + 1)
    assert.equal(old.length, 1)
    assert.match(old[0].id, /^a:sync:old:/)
    assert.ok(old[0].text.includes(stamp))
  }
})

test("customer IDs keep identical names separate and silence changes which group is most urgent", () => {
  const fresh = row("fresh", { waiting: 1 })
  const failed = row("failed", { licensesLastSyncStatus: "failed" })
  const mixed = read(fresh, failed)
  const urgent = mixed.find(item => item.state === "error")
  const duplicate = [...mixed, { ...urgent }]
  const visible = splitSilenced(duplicate, {})
  assert.equal(visible.shown.length, 5)
  const groups = attentionGroups(visible.shown)
  assert.deepEqual(groups.map(group => group.key), ["failed", "fresh"])
  assert.deepEqual(groups[1].items.map(item => item.id.split(":")[1]), ["requests", "suspended", "renewing", "ending"])
  const silenced = { [preferenceId(urgent.id)]: null }
  const split = splitSilenced(duplicate, silenced)
  assert.equal(split.hidden.length, 1)
  assert.deepEqual(attentionGroups(split.shown).map(group => group.key), ["fresh"])
  const refreshed = read(row("failed", { licensesLastSyncSuccessAt: readAt, suspended: 0, suspendedIds: [], endingKeys: [], renewingKeys: [] }))
  assert.deepEqual(splitSilenced(refreshed, silenced), { shown: [], hidden: [] })
  assert.equal(splitSilenced(read(row("failed", { licensesLastSyncSuccessAt: readAt })), silenced).shown.length, 3)
})

test("active customers keep local orders, old seat checks keep their own date, and inactive customers have no license work", () => {
  const customer = row("a", { waiting: 1, licensesLastSyncStatus: "failed", renewals: { due: 1 },
    differingRequestIds: ["order"], oldestDifferenceAt: "2027-03-26T23:30:00Z" })
  const items = read(customer)
  assert.equal(items.length, 4)
  assert.match(items.find(item => item.id.includes(":verification:")).text, /differed .*27.03.2027, 00:30 Vienna time/)
  assert.match(items.find(item => item.id.includes(":renewal-due:")).inventoryNote, /28.03.2027, 00:30 Vienna time.*not checked/)
  assert.deepEqual(read(row("a", { syncPaused: true, waiting: 1 })).map(item => item.action), ["Review requests"])
  for (const status of ["suspended", "ended"]) assert.deepEqual(read({ ...customer, status }).map(item => item.action), ["Review customer"])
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
  assert.equal(page(null)[0].transient, true)
  assert.match(page(null)[0].text, /could not be loaded/)
})

test("partner seat figures state the age of their source and future dates never appear as a successful sync", () => {
  const overview = at => buildOverview({ audience: "partner", partnerAdmin: true, readAt, licensesEnabled: true,
    links: buildLinks(scope), devices: { data: null }, autopilotEnabled: false, requests: { data: [] },
    subscriptions: { data: [{ status: "active", quantity: 5 }] },
    licenseSync: { licensesSyncEnabled: true, licensesLastSyncSuccessAt: at, licensesLastSyncStatus: "success" } })
  const seats = at => overview(at).standing.find(item => item.topic === "Licenses")
  assert.match(seats(sync).proof, /synced 28.03.2027, 00:30 Vienna time/)
  assert.match(seats("2027-03-26T23:30:00Z").proof, /saved 27.03.2027, 00:30 Vienna time/)
  assert.match(seats("2027-04-01T10:00:00Z").proof, /inventory not checked/)
  assert.equal(overview("2027-04-01T10:00:00Z").licensesAsOf, null)
})

test("duplicate identifiers cannot silence a transient failure or count the same alert twice", () => {
  const [item] = read(row("a", { licensesLastSyncStatus: "failed" }))
  const error = { ...item, transient: true }
  for (const duplicates of [[item, error], [error, item]])
    assert.deepEqual(splitSilenced(duplicates, { [preferenceId(item.id)]: null }), { shown: [error], hidden: [] })
})
