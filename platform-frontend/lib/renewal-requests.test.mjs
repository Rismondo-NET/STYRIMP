import assert from "node:assert/strict"
import test from "node:test"
import { buildOverview } from "./overview.ts"
import { storedAttention } from "./overview-attention.ts"
import { renewalChoice, renewalDay, renewalFacts, renewalNextStep, renewalStateLabels } from "./renewal-requests.ts"
import { submitLicenseRequests } from "./license-requests.ts"

const possible = { quantity: 10, renewalRequest: { possible: true, date: "2027-03-14", reason: null } }
const blocked = { quantity: 10, renewalRequest: { possible: false, date: null, reason: "Automatic renewal is off." } }

test("a renewal date is a calendar day and reads the same everywhere", () => {
  assert.equal(renewalDay("2027-03-14"), "14.03.2027")
  assert.equal(renewalDay("2026-12-31"), "31.12.2026")
  assert.equal(renewalDay(null), "—")
  assert.equal(renewalDay("14.03.2027"), "—")
})

test("fewer seats go to the renewal by default, more seats and no seat change never do", () => {
  assert.deepEqual(renewalChoice("change_quantity", "8", possible), { offered: true, date: "2027-03-14", reason: null, atRenewal: true })
  assert.equal(renewalChoice("change_quantity", "8", possible, "now").atRenewal, false)
  for (const quantity of ["10", "12", "", "0", "abc"]) assert.equal(renewalChoice("change_quantity", quantity, possible, "renewal").offered, false, quantity)
  assert.deepEqual(renewalChoice("cancel", "10", possible), { offered: true, date: "2027-03-14", reason: null, atRenewal: false })
  assert.equal(renewalChoice("cancel", "10", possible, "renewal").atRenewal, true)
  for (const action of ["suspend", "reactivate"]) assert.equal(renewalChoice(action, "5", possible, "renewal").offered, false)
})

test("when the renewal is not possible the reason is shown and nothing is requested at renewal", () => {
  assert.deepEqual(renewalChoice("change_quantity", "8", blocked, "renewal"), { offered: false, date: null, reason: "Automatic renewal is off.", atRenewal: false })
  assert.equal(renewalChoice("cancel", "10", blocked).reason, "Automatic renewal is off.")
  // More seats have only one way, so no reason is needed.
  assert.equal(renewalChoice("change_quantity", "12", blocked).reason, null)
  for (const item of [undefined, { quantity: 10 }, { quantity: 10, renewalRequest: { possible: true, date: null, reason: null } }])
    assert.equal(renewalChoice("cancel", "10", item, "renewal").offered, false)
})

test("a request at renewal carries the date the person saw, and a request now carries nothing", async () => {
  const sent = []
  const send = async (url, init) => { sent.push(JSON.parse(init.body)); return { ok: true, status: 200, json: async () => ({ id: "r", actionType: "cancel", status: "renewal_pending" }) } }
  const draft = { id: "a", title: "A", actionType: "cancel", requestedQuantity: "", targetOfferId: "o" }
  await submitLicenseRequests("/actions", [{ ...draft, atRenewal: true, renewalDate: "2027-03-14" }, { ...draft, id: "b", atRenewal: false }], send)
  assert.equal(sent[0].atRenewal, true)
  assert.equal(sent[0].renewalDate, "2027-03-14")
  assert.equal("atRenewal" in sent[1] || "renewalDate" in sent[1], false)
})

test("every state has a label and a next step in the words of each audience", () => {
  for (const state of Object.keys(renewalStateLabels)) for (const admin of [true, false]) assert.ok(renewalNextStep(state, admin).endsWith("."), state)
  assert.match(renewalNextStep("due", true), /Schedule this in Partner Center, then mark it as scheduled/)
  assert.doesNotMatch(renewalNextStep("needs_review", true, false), /mark it as scheduled/)
  assert.match(renewalNextStep("needs_review", true, true), /mark it as scheduled with a note/)
  assert.match(renewalNextStep("approved", false), /Nothing changes at Microsoft before that/)
  assert.deepEqual(Object.values(renewalStateLabels), ["Waiting for approval", "Approved", "Due soon", "Due", "Check needed", "Cannot be confirmed", "Completed", "Closed"])
})

const row = (id, state, date, extra = {}) => ({ id, status: "renewal_approved", actionType: "cancel", createdAt: "2026-09-01T00:00:00Z", updatedAt: "2026-09-02T00:00:00Z",
  renewal: { date, seats: 5, state, reviewReason: null }, ...extra })
const rows = [row("a", "due_soon", "2026-09-10"), row("b", "due_soon", "2026-09-08", { updatedAt: "2026-09-03T00:00:00Z" }), row("c", "due", "2026-09-01"),
  row("d", "needs_review", "2026-09-20", { status: "renewal_pending" }), row("e", "waiting", "2026-10-01", { status: "renewal_pending" }), row("f", "unconfirmed", "2026-10-02"), row("g", "completed", "2026-09-01")]

test("only states that need a person are counted, an unconfirmed or finished request is not", () => {
  assert.deepEqual(renewalFacts(rows), { dueSoon: 2, due: 1, needsReview: 1, newestAt: "2026-09-03T00:00:00Z", nextDate: "2026-09-08" })
  assert.deepEqual(renewalFacts([row("x", "unconfirmed", "2026-10-01"), { id: "y", status: "approved", updatedAt: "2026-09-01T00:00:00Z" }]),
    { dueSoon: 0, due: 0, needsReview: 0, newestAt: null, nextDate: null })
})

const links = { licenses: "/l", subscriptions: "/s", orders: "/o", devices: "/d", registerDevice: "/r" }
const build = (requests, extra = {}) => buildOverview({ audience: "partner", partnerAdmin: true, readAt: "2026-09-05T10:00:00Z", licensesEnabled: true, azureEnabled: true, canRequest: true, canOrder: true,
  canRegisterDevices: false, views: { licenses: true, devices: false }, devices: { data: null, error: null }, subscriptions: { data: [], error: null }, requests: { data: requests, error: null },
  licenseSync: { licensesSyncEnabled: true, licensesLastSyncSuccessAt: "2026-09-05T08:00:00Z", licensesLastSyncStatus: "success" }, links, ...extra })

test("staff see due soon, due and check needed on Overview, in the words of the other alerts", () => {
  const texts = build(rows).attention.map(item => item.text)
  assert.ok(texts.includes("1 renewal request needs a check. The subscription no longer matches the request."))
  assert.ok(texts.includes("1 renewal request is due. Schedule it in Partner Center, then mark it as scheduled."))
  assert.ok(texts.includes("2 renewal requests are due soon."))
  const soon = build(rows).attention.find(item => item.id.startsWith("renewal-soon"))
  assert.equal(soon.due, "2026-09-08")
  assert.equal(soon.href, "/o")
  assert.deepEqual(build([row("x", "waiting", "2026-10-01", { status: "renewal_pending" })]).attention.map(item => item.text), ["1 request is waiting for approval."])
})

test("an approved request at renewal is not 'to order' and customers see no renewal alert", () => {
  const approved = [row("a", "approved", "2026-12-01")]
  assert.deepEqual(build(approved).attention, [])
  assert.equal(build(approved).standing.find(item => item.topic === "Orders").proof, "1 to order")
  assert.deepEqual(build(rows, { audience: "customer", partnerAdmin: false }).attention.filter(item => item.id.startsWith("renewal")), [])
})

test("the stored alerts of the bell speak the same words", () => {
  const scope = { variant: "admin", roles: ["Partner.Admin"], customerId: "c1" }
  const data = { readAt: "2026-09-05T10:00:00Z", customers: [{ id: "c1", name: "Example", status: "active", devices: null,
    licenses: { hasSubscriptions: true, licensesSyncEnabled: true, licensesLastSyncSuccessAt: "2026-09-05T08:00:00Z", suspended: 0, waiting: 2, toOrder: 0, renewals: renewalFacts(rows) } }] }
  assert.deepEqual(storedAttention(data, scope).items.map(item => item.text), build(rows).attention.map(item => item.text))
  assert.deepEqual(storedAttention(data, { ...scope, roles: [] }).items.filter(item => item.id.includes("renewal")), [])
})
