import test from "node:test"
import assert from "node:assert/strict"
import { consentAddress, availableActions } from "./access-requests.ts"
import { accessAttention } from "./overview-attention.ts"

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
    "customers/example/identities/identity/approve", "customers/example/identities/identity/return-to-guest"]) {
    assert.equal(settingsLimit("https://example.test/api/v1/admin/" + path), 4096)
  }
})
