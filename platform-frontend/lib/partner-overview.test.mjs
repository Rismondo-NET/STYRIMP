import test from "node:test"
import assert from "node:assert/strict"
import { needsSetup, partnerSummary } from "./partner-overview.ts"

const scope = { variant: "admin", roles: ["Partner.Admin"] }
const readAt = "2026-04-20T18:15:00Z"
const customers = ["a", "b"].map(id => ({
  id, name: "Customer " + id, status: "active", allowedModules: ["autopilot"],
  autopilotPartnerCenterLastSyncedAt: readAt, autopilotPartnerCenterDeviceCount: 2,
}))
const rows = customers.map(({ id, name, status }) => ({
  id, name, status, devices: { syncedAt: readAt, unidentified: 0 },
  licenses: { licensesSyncEnabled: true, licensesLastSyncSuccessAt: readAt, hasSubscriptions: false, waiting: 0, toOrder: 0, suspended: 0 },
}))

test("only required checks keep setup visible, including unreadable ones", () => {
  const done = { connected: true, customer: true, synced: true, backup: true }
  assert.equal(needsSetup({ ...done, missingExpiry: true }), true)
  assert.equal(needsSetup({ ...done, prices: null, approved: false, signIn: false }), false)
  for (const step of Object.keys(done)) for (const value of [false, null]) assert.equal(needsSetup({ ...done, [step]: value }), true)
})

test("a failed alert source or changed scope cannot report zero orders or all clear", () => {
  for (const data of [null, { readAt, customers: rows.slice(1) }, { readAt, customers: rows.map(r => ({ ...r, licenses: null })) }]) {
    const summary = partnerSummary(customers, data, scope)
    assert.equal(summary.orders, null)
    assert.equal(summary.snapshot.items[0].state, "error")
    assert.equal(summary.registered, 4)
  }
  const ok = partnerSummary(customers, { readAt, customers: rows }, scope)
  assert.equal(ok.orders, 0)
  assert.deepEqual(ok.snapshot.items, [])
})

test("a customer access pause leads the alerts, even when the others are unavailable", () => {
  for (const data of [null, { readAt, accessPaused: true, customers: rows }]) for (const state of [true, null]) {
    const { items } = partnerSummary(customers, data, scope, state).snapshot
    assert.equal(items[0].id, "access-recovery")
    assert.equal(items[0].customer, undefined)
    assert.equal(items.filter(item => item.id === "access-recovery").length, 1)
  }
})

test("failures precede approvals and deadlines, with links scoped to each customer", () => {
  const failed = { ...customers[1], autopilotPartnerCenterLastFailedAt: "2026-04-20T18:16:00Z" }
  const data = { readAt, customers: [{ ...rows[0], oldestPendingAt: readAt, licenses: { ...rows[0].licenses, renewingKeys: ["id:2026-05-01"] } }, rows[1]] }
  const result = partnerSummary([customers[0], failed], data, scope)
  assert.equal(result.registered, 4)
  assert.equal(result.outdated, 1)
  for (const count of [undefined, null, NaN]) {
    assert.equal(partnerSummary([customers[0], { ...failed, autopilotPartnerCenterDeviceCount: count }], data, scope).registered, null)
  }
  const [failure, approval, renewal] = result.snapshot.items
  assert.equal(failure.customer, failed.name)
  assert.match(failure.href, /customerId=b#sync$/)
  assert.match(approval.href, /access-requests\?customerId=a$/)
  assert.match(renewal.text, /01\.05\.2026 \(in 11 days\)/)
  assert.match(renewal.href, /customerId=a&tab=subscriptions&renewal=renewing$/)
})

test("server figures match device failures to the alert scope and reject a changed membership", () => {
  const figures = { groups: [{ ids: ["a", "b"], status: "active", devices: true, licenses: false }], active: 2,
    registered: 4, single: null, failures: [{ id: "b", name: "Customer b", status: "active", autopilotPartnerCenterLastFailedAt: readAt }] }
  const summary = partnerSummary(figures, { readAt, customers: rows }, scope)
  assert.equal(summary.registered, 4)
  assert.equal(summary.outdated, 1)
  assert.equal(summary.orders, 0)
  assert.equal(summary.snapshot.items[0].customer, "Customer b")
  assert.equal(partnerSummary(figures, { readAt, customers: [rows[0], { ...rows[1], id: "c" }] }, scope).orders, null)
})

test("one staff check for the administrator across all customers until confirmed", () => {
  const alerts = (roles, staffCheckRequired) => partnerSummary(customers, { readAt, customers: rows, staffCheckRequired },
    { ...scope, roles }).snapshot.items.filter(item => item.id === "staff-check")
  assert.deepEqual(alerts(scope.roles, true).map(item => item.href), ["/msp/settings/client-secrets"])
  assert.deepEqual(alerts(scope.roles, undefined), [])
  assert.deepEqual(alerts(["Partner.DeviceOperator"], true), [])
})

test("staff confirmation and former guest alerts can appear together only for an administrator", () => {
  const data = { readAt, staffCheckRequired: true, customers: [{ ...rows[0], formerGuestsOnly: true }, rows[1]] }
  const alerts = roles => partnerSummary(customers, data, { ...scope, roles }).snapshot.items.map(item => item.id)
  assert.deepEqual(alerts(scope.roles), ["a:former-guests", "staff-check"])
  assert.deepEqual(alerts(["Partner.DeviceOperator"]), [])
})
