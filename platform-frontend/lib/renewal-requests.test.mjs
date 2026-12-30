import assert from "node:assert/strict"
import test from "node:test"
import { buildOverview } from "./overview.ts"
import { storedAttention } from "./overview-attention.ts"
import { verificationLabel, draftChanges, draftSeen, seatChange, seenAfterEdit, renewalChoice, renewalDay, renewalFacts, renewalNextStep, renewalStateLabels } from "./renewal-requests.ts"
import { requestBody, submitLicenseRequests } from "./license-requests.ts"

const possible = { quantity: 10, renewalRequest: { possible: true, date: "2027-03-14", reason: null } }
const blocked = { quantity: 10, renewalRequest: { possible: false, date: null, reason: "Automatic renewal is off." } }

test("only staff see verification details and customers see an explicit confirmation", () => {
  for (const [state, label] of Object.entries({ confirmed: "Confirmed by Partner Center", pending: "Not visible yet", differs: "Differs", uncheckable: "Cannot be checked" })) {
    const row = { status: "executed", verification: { state, observed: "private" } }
    assert.equal(verificationLabel(row, true), label)
    assert.equal(verificationLabel(row, false), null)
    assert.equal(verificationLabel({ ...row, status: "approved" }, true), null)
  }
  const observed = { status: "executed", verification: { state: "pending", matchesAtLastCheck: true, readAt: "2026-12-30T12:00:00Z" } }
  assert.equal(verificationLabel(observed, true), "Matches at last check")
  assert.equal(verificationLabel(observed, false), null)
  assert.equal(verificationLabel({ status: "executed", confirmedByMicrosoft: true }, false), "Confirmed by Microsoft")
})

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

test("auto-renew off can allow cancellation alone, and staff confirm it without a rejection warning", () => {
  const item = { quantity: 10, renewalRequest: { ...blocked.renewalRequest, date: "2027-03-14", cancellationPossible: true } }
  assert.equal(renewalChoice("cancel", "10", item, "renewal").atRenewal, true)
  assert.equal(renewalChoice("change_quantity", "8", item, "renewal").offered, false)
  const request = { state: "approved", status: "renewal_approved", confirmCancellation: true }
  const step = renewalNextStep({ ...request, admin: true })
  assert.match(step, /Auto-renew is off.*Cancel.*Mark as scheduled.*note/)
  assert.doesNotMatch(step, /reject|withdraw/)
  assert.doesNotMatch(renewalNextStep({ ...request, admin: false }), /Auto-renew|Cancel/)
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
  for (const state of Object.keys(renewalStateLabels)) for (const admin of [true, false]) for (const status of ["renewal_pending", "renewal_approved"])
    assert.ok(renewalNextStep({ state, status, admin }).endsWith("."), state)
  assert.deepEqual(Object.values(renewalStateLabels), ["Waiting for approval", "Approved", "Due soon", "Due", "Check needed", "Cannot be confirmed", "Completed", "Closed"])
})

test("the next step follows the stored status, not the date: only an approved request is scheduled", () => {
  for (const state of ["due_soon", "due", "waiting"]) {
    assert.match(renewalNextStep({ state, status: "renewal_pending", admin: true }), /^Approve or reject this request/, state)
    assert.doesNotMatch(renewalNextStep({ state, status: "renewal_pending", admin: true }), /Schedule this/)
    assert.doesNotMatch(renewalNextStep({ state, status: "renewal_pending", admin: false }), /schedules the change/)
  }
  for (const state of ["due_soon", "due", "approved"]) {
    assert.match(renewalNextStep({ state, status: "renewal_approved", admin: true }), /Schedule this in Partner Center, then mark it as scheduled/)
    assert.match(renewalNextStep({ state, status: "renewal_approved", admin: false }), /Nothing changes at Microsoft before that/)
  }
  assert.equal(renewalNextStep({ state: "unconfirmed", status: "renewal_approved", admin: true }), "Sync licenses to confirm the details.")
  assert.equal(renewalNextStep({ state: "unconfirmed", status: "renewal_pending", admin: true }), "Sync licenses to confirm the details.")
  assert.doesNotMatch(renewalNextStep({ state: "needs_review", status: "renewal_pending", admin: true, canComplete: false }), /mark it as scheduled/)
  assert.match(renewalNextStep({ state: "needs_review", status: "renewal_approved", admin: true, canComplete: true }), /mark it as scheduled with a note/)
})

const row = (id, state, date, extra = {}) => ({ id, status: "renewal_approved", actionType: "cancel", createdAt: "2026-09-01T00:00:00Z", updatedAt: "2026-09-02T00:00:00Z",
  renewal: { date, seats: 5, state, reviewReason: null }, ...extra })
const NOW = Date.parse("2026-09-05T10:00:00Z")
const rows = [row("a", "due_soon", "2026-09-10"), row("b", "due_soon", "2026-09-08", { updatedAt: "2026-09-03T00:00:00Z" }), row("c", "due", "2026-09-01"),
  row("d", "needs_review", "2026-09-20", { status: "renewal_pending" }), row("e", "waiting", "2026-10-01", { status: "renewal_pending" }), row("f", "unconfirmed", "2026-10-02"), row("g", "completed", "2026-09-01"),
  row("h", "unconfirmed", "2026-09-05"), row("i", "unconfirmed", "2026-09-02"), row("j", "unconfirmed", "2026-09-09")]

test("a request that cannot be confirmed is counted by its date like the API does: today, within seven days, passed", () => {
  const facts = renewalFacts(rows, NOW)
  assert.deepEqual(facts, { dueSoon: 3, due: 2, needsReview: 2, newestAt: "2026-09-03T00:00:00Z", nextDate: "2026-09-08" })
  const unconfirmed = (...dates) => dates.map((date, i) => row("u" + i, "unconfirmed", date))
  const counted = (dates, now = NOW) => { const { dueSoon, due, needsReview } = renewalFacts(unconfirmed(...dates), now); return [dueSoon, due, needsReview] }
  assert.deepEqual(counted(["2026-09-04"]), [0, 0, 1])
  assert.deepEqual(counted(["2026-09-05"]), [0, 1, 0])
  assert.deepEqual(counted(["2026-09-06", "2026-09-12"]), [2, 0, 0])
  assert.deepEqual(counted(["2026-09-13", "2027-01-01"]), [0, 0, 0])
  // Vienna is already on the 5th at 00:30, although it is still the 4th in UTC.
  assert.deepEqual(counted(["2026-09-05"], Date.parse("2026-09-04T22:30:00Z")), [0, 1, 0])
  assert.deepEqual(counted(["2026-09-05"], Date.parse("2026-09-05T22:30:00Z")), [0, 0, 1])
  assert.deepEqual(renewalFacts([row("x", "completed", "2026-09-05"), { id: "y", status: "approved", updatedAt: "2026-09-01T00:00:00Z" }], NOW),
    { dueSoon: 0, due: 0, needsReview: 0, newestAt: null, nextDate: null })
})

const links = { licenses: "/l", subscriptions: "/s", orders: "/o", devices: "/d", registerDevice: "/r" }
const build = (requests, extra = {}) => buildOverview({ audience: "partner", partnerAdmin: true, readAt: "2026-09-05T10:00:00Z", licensesEnabled: true, azureEnabled: true, canRequest: true, canOrder: true,
  canRegisterDevices: false, views: { licenses: true, devices: false }, devices: { data: null, error: null }, subscriptions: { data: [], error: null }, requests: { data: requests, error: null },
  licenseSync: { licensesSyncEnabled: true, licensesLastSyncSuccessAt: "2026-09-05T08:00:00Z", licensesLastSyncStatus: "success" }, links, ...extra })

test("staff see due soon, due and check needed on Overview, in words that fit waiting and approved requests alike", () => {
  const texts = build(rows).attention.map(item => item.text)
  assert.ok(texts.includes("2 renewal requests need a check. Review them in Orders."))
  assert.ok(texts.includes("2 renewal requests are due today. Review them in Orders."))
  assert.ok(texts.includes("3 renewal requests are due within 7 days. Review them in Orders."))
  assert.ok(texts.every(text => !text.includes("Schedule")))
  const soon = build(rows).attention.find(item => item.id.startsWith("renewal-soon"))
  assert.equal(soon.due, "2026-09-08")
  assert.equal(soon.href, "/o")
  assert.deepEqual(build([row("x", "waiting", "2026-10-01", { status: "renewal_pending" })]).attention.map(item => item.text), ["1 request is waiting for approval."])
})

test("an approved request at renewal is approved, not 'to order', and customers see no renewal alert", () => {
  const approved = [row("a", "approved", "2026-12-01")]
  assert.deepEqual(build(approved).attention, [])
  assert.equal(build(approved).standing.find(item => item.topic === "Orders").proof, "1 approved")
  assert.deepEqual(build(rows, { audience: "customer", partnerAdmin: false }).attention.filter(item => item.id.startsWith("renewal")), [])
})

test("the stored alerts of the bell speak the same words", () => {
  const scope = { variant: "admin", roles: ["Partner.Admin"], customerId: "c1" }
  const data = { readAt: "2026-09-05T10:00:00Z", customers: [{ id: "c1", name: "Example", status: "active", devices: null,
    licenses: { hasSubscriptions: true, licensesSyncEnabled: true, licensesLastSyncSuccessAt: "2026-09-05T08:00:00Z", suspended: 0, waiting: 2, toOrder: 0, renewals: renewalFacts(rows, NOW) } }] }
  assert.deepEqual(storedAttention(data, scope).items.map(item => item.text), build(rows).attention.map(item => item.text))
  assert.deepEqual(storedAttention(data, { ...scope, roles: [] }).items.filter(item => item.id.includes("renewal")), [])
})

const seatsItem = (extra = {}) => ({ quantity: 68, renewalRequest: { possible: true, date: "2027-03-14", reason: null }, ...extra })
const reduction = { actionType: "change_quantity", requestedQuantity: "60" }
const seen = draftSeen(reduction, seatsItem())

test("a draft keeps the timing it was shown with, also the preselected one, the date and the original seats", () => {
  assert.deepEqual(seen, { seats: 68, timing: "renewal", date: "2027-03-14" })
  assert.deepEqual(draftSeen({ actionType: "change_quantity", requestedQuantity: "68" }, seatsItem()), { seats: 68, timing: "now", date: null })
  assert.deepEqual(draftSeen({ actionType: "cancel", requestedQuantity: "68", timing: "now" }, seatsItem()), { seats: 68, timing: "now", date: null })
  assert.deepEqual(draftChanges({ ...reduction, seen }, seatsItem()), [])
})

test("60 of 68 seats at renewal is never sent as an increase after the inventory fell to 50", () => {
  const changes = draftChanges({ ...reduction, seen }, seatsItem({ quantity: 50 }))
  assert.deepEqual(changes, ["The subscription now has 50 seats, it had 68.", "The request would no longer reduce the seats at renewal."])
  // The same holds for a draft the person pinned to the renewal.
  assert.equal(draftChanges({ ...reduction, timing: "renewal", seen }, seatsItem({ quantity: 50 })).length, 2)
})

test("a changed date, a closed renewal and a reduction that appeared are named and need the person again", () => {
  assert.deepEqual(draftChanges({ ...reduction, seen }, seatsItem({ renewalRequest: { possible: true, date: "2027-03-15", reason: null } })), ["The renewal date changed from 14.03.2027 to 15.03.2027."])
  assert.deepEqual(draftChanges({ ...reduction, seen }, seatsItem({ renewalRequest: { possible: false, date: null, reason: "Automatic renewal is off." } })), ["A request at renewal is no longer possible."])
  assert.deepEqual(draftChanges({ ...reduction, timing: "renewal", seen }, seatsItem({ renewalRequest: undefined })), ["A request at renewal is no longer possible."])
  // Created while the seats were not reduced (now), and a refresh makes it a reduction: it would move to the renewal.
  const now = { actionType: "change_quantity", requestedQuantity: "60", seen: { seats: 55, timing: "now", date: null } }
  assert.deepEqual(draftChanges(now, seatsItem({ quantity: 70 })), ["The subscription now has 70 seats, it had 55.", "The request would now happen at renewal on 14.03.2027, not now."])
})

test("what the person did not look at and what does not matter changes nothing", () => {
  const cancel = { actionType: "cancel", requestedQuantity: "68", seen: draftSeen({ actionType: "cancel", requestedQuantity: "68" }, seatsItem()) }
  // The seats do not matter to a cancellation, and a person who chose now stays on now when the date moves.
  assert.deepEqual(draftChanges(cancel, seatsItem({ quantity: 50, renewalRequest: { possible: true, date: "2027-04-01", reason: null } })), [])
  assert.deepEqual(draftChanges({ ...cancel, timing: "renewal", seen: draftSeen({ ...cancel, timing: "renewal" }, seatsItem()) }, seatsItem({ renewalRequest: { possible: true, date: "2027-04-01", reason: null } })),
    ["The renewal date changed from 14.03.2027 to 01.04.2027."])
  assert.deepEqual(draftChanges({ ...reduction }, seatsItem({ quantity: 50 })), [])
  assert.deepEqual(draftChanges({ ...reduction, seen }, undefined), [])
  assert.deepEqual(draftChanges({ actionType: "suspend", requestedQuantity: "", seen }, seatsItem({ quantity: 50 })), [])
})

test("a cancellation sends no number of seats, whatever the cart still holds", async () => {
  const filled = { id: "a", title: "A", actionType: "cancel", requestedQuantity: "68", requestedSeatDelta: "-8", targetOfferId: "o", atRenewal: true, renewalDate: "2027-03-14" }
  const body = requestBody(filled)
  assert.equal("requestedQuantity" in body || "requestedSeatDelta" in body, false)
  assert.equal(body.atRenewal, true)
  const sent = []
  await submitLicenseRequests("/actions", [filled, { ...filled, id: "b", atRenewal: false }], async (url, init) => { sent.push(JSON.parse(init.body)); return { ok: true, status: 200, json: async () => ({ id: "r", actionType: "cancel", status: "renewal_pending" }) } })
  assert.deepEqual(sent.map(item => Object.keys(item).filter(key => key.startsWith("requested"))), [[], []])
  // A seat change keeps its number.
  assert.equal(requestBody({ ...filled, actionType: "change_quantity" }).requestedQuantity, 68)
})

test("an edit while the subscription is loading keeps what the person had chosen", () => {
  const cancel = { actionType: "cancel", requestedQuantity: "68", timing: "renewal" }
  const draft = { ...cancel, seen: draftSeen(cancel, seatsItem()) }
  const edited = { ...draft, confirmationNote: "As agreed" }
  const kept = seenAfterEdit(draft, edited, undefined)
  assert.deepEqual(kept, draft.seen)
  assert.equal(draftChanges({ ...edited, seen: kept }, seatsItem({ renewalRequest: { possible: false, date: null, reason: null } })).length, 1)
})

test("the seat change is counted against the current inventory", () => {
  assert.equal(seatChange("change_quantity", "60", seatsItem()), "Removes 8 of the current 68 seats.")
  assert.equal(seatChange("change_quantity", "60", seatsItem({ quantity: 50 })), "Adds 10 seats to the current 50. This is requested for now, not for the renewal.")
  assert.equal(seatChange("change_quantity", "50", seatsItem({ quantity: 50 })), null)
  assert.equal(seatChange("cancel", "60", seatsItem()), null)
})
