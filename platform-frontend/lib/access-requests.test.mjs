import test from "node:test"
import assert from "node:assert/strict"
import { consentAddress, availableActions, assignment, guestChange } from "./access-requests.ts"
import { accessAttention } from "./overview-attention.ts"

test("guest changes keep the precise suspension time and only reopening requires an active customer", () => {
  const guest = { customerStatus: "active", paused: false, suspendedAt: "2026-12-30T12:34:56.123456Z" }
  assert.deepEqual(guestChange(guest), { suspended: false, expectedSuspendedAt: guest.suspendedAt })
  for (const blocked of [{ ...guest, paused: true }, { ...guest, customerStatus: "suspended" }]) {
    assert.equal(guestChange(blocked), null)
    assert.deepEqual(guestChange({ ...blocked, suspendedAt: null }), { suspended: true, expectedSuspendedAt: null })
  }
})

test("consent uses only a known tenant and configured app", () => {
  const tenant = "00000000-0000-0000-0000-000000000001"
  const app = "00000000-0000-0000-0000-000000000002"
  assert.equal(consentAddress(tenant, app), `https://login.microsoftonline.com/${tenant}/adminconsent?client_id=${app}`)
  assert.equal(consentAddress(undefined, app), null)
  assert.equal(consentAddress(tenant, null), null)
  assert.equal(consentAddress("common", app), null)
})

const customer = { id: "example", name: "Example customer", status: "active", oldestPendingAt: "2026-05-01T10:00:00Z" }
for (const [status, expected] of Object.entries({
  Pending: ["approve", "reject"], Approved: ["change-role", "suspend", "revoke"],
  Suspended: ["reactivate", "revoke"], Rejected: ["allow-request"], Revoked: ["allow-request"],
})) {
  test(`${status} offers just the applicable decisions and none while saving`, () => {
    assert.deepEqual(availableActions({ status }, customer, true, false), expected)
    assert.deepEqual(availableActions({ status }, customer, true, true), [])
    assert.deepEqual(availableActions({ status }, customer, false, false), [])
  })
}
test("only an approved, transferred guest can return and a hold prevents grants", () => {
  const guest = { status: "Approved", guestBlocked: true }
  assert.ok(availableActions(guest, customer, true, false).includes("return-to-guest"))
  for (const blocked of [{ ...customer, paused: true }, { ...customer, status: "suspended" }]) {
    assert.deepEqual(availableActions(guest, blocked, true, false), ["suspend", "revoke"])
    assert.deepEqual(availableActions({ status: "Pending" }, blocked, true, false), ["reject"])
  }
})
test("access alerts give administrators the customer, age and exact request scope", () => {
  const admin = { variant: "admin", roles: ["Partner.Admin"] }
  const [item] = accessAttention(customer, admin, "2026-05-01T10:24:00Z")
  assert.equal(item.customer, "Example customer")
  assert.match(item.text, /24 min/)
  assert.doesNotMatch(item.text, /Example customer/)
  assert.match(item.href, /access-requests\?customerId=example$/)
  assert.deepEqual(accessAttention(customer, { ...admin, variant: "customer" }), [])
  assert.deepEqual(accessAttention(customer, { ...admin, roles: ["Partner.DeviceOperator"] }), [])
})

test("the web proxy applies settings protection to the list, switches and decisions", async () => {
  const { settingsLimit } = await import("./settings-access.ts")
  for (const path of ["customer-sign-in", "customer-sign-in/requests", "customer-sign-in/example", "customer-sign-in/new-guests",
    "customer-sign-in/guests", "customer-sign-in/customer/guests/user",
    "customers/example/identities/identity/approve", "customers/example/identities/identity/return-to-guest"]) {
    assert.equal(settingsLimit("https://example.test/api/v1/admin/" + path), 4096)
  }
})

test("the right to request changes is sent explicitly and can change without a new role", () => {
  const person = { role: "Customer.Viewer", mayRequestChanges: false }
  assert.deepEqual(assignment(person, "approve", "", undefined), { role: "", mayRequestChanges: false, valid: false })
  assert.deepEqual(assignment(person, "approve", "Customer.Viewer", true), { role: "Customer.Viewer", mayRequestChanges: true, valid: true })
  // Only the right changes: the current role is copied.
  assert.deepEqual(assignment(person, "change-role", "", true), { role: "Customer.Viewer", mayRequestChanges: true, valid: true })
  assert.equal(assignment(person, "change-role", "", undefined).valid, false)
  assert.equal(assignment(person, "change-role", "Customer.Viewer", false).valid, false)
  assert.equal(assignment({ ...person, mayRequestChanges: true }, "change-role", "Customer.Admin", undefined).mayRequestChanges, true)
  assert.equal(assignment({ ...person, mayRequestChanges: true }, "change-role", "", false).valid, true)
})
