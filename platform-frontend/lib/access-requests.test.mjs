import test from "node:test"
import assert from "node:assert/strict"
import { consentAddress, availableActions, assignment, nextStep } from "./access-requests.ts"
import { accessAttention } from "./overview-attention.ts"

test("former accounts give a next step without guessing who owns an approval", () => {
  const record = { customerId: "example", customerStatus: "active" }
  const settings = { configured: true, customers: [{ id: "example", enabled: true }] }
  assert.equal(nextStep(record, settings), "Ask the person to sign in")
  settings.customers[0].approved = 1
  assert.match(nextStep(record, settings), /another record/)
  settings.customers[0].pending = 1
  assert.match(nextStep(record, settings), /pending/)
  assert.match(nextStep({ ...record, suspendedAt: "then" }, settings), /without continuing/)
  assert.match(nextStep(record, { ...settings, configured: false }), /Turn on/)
  const [issue] = accessAttention({ ...customer, formerGuestsOnly: true }, { variant: "admin", roles: ["Partner.Admin"] })
  assert.match(issue.href, /former-guests\?customerId=example$/)
})

test("consent uses only a known tenant and configured app", () => {
  const tenant = "00000000-0000-0000-0000-000000000001"
  const app = "00000000-0000-0000-0000-000000000002"
  assert.equal(consentAddress(tenant, app), `https://login.microsoftonline.com/${tenant}/adminconsent?client_id=${app}`)
  for (const old of [`{${tenant}}`, `(${tenant})`, tenant.replaceAll("-", ""), ` ${tenant} `]) assert.equal(consentAddress(old, app), consentAddress(tenant, app))
  for (const bad of [`{${tenant}`, `(${tenant}}`, `${tenant}/x`, tenant.slice(1)]) assert.equal(consentAddress(bad, app), null)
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
test("no approval restores guest access and a hold prevents grants", () => {
  const guest = { status: "Approved", guestBlocked: true }
  assert.ok(!availableActions(guest, customer, true, false).includes("return-to-guest"))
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

test("only administrators see an app outage, alongside exactly one pending alert", () => {
  const scope = { variant: "admin", roles: ["Partner.Admin"] }
  const outage = { ...customer, signInUnavailable: true }
  assert.equal(accessAttention(outage, scope).length, 2)
  assert.equal(accessAttention({ ...outage, oldestPendingAt: null }, scope)[0].action, "Check app registration")
  assert.deepEqual(accessAttention({ ...customer, oldestPendingAt: null }, scope), [])
  for (const role of ["Partner.DeviceOperator", "Customer.Admin", "Customer.Viewer", "Customer.DeviceOperator", "Customer.LicenseManager", "Customer.BillingReader"]) {
    assert.deepEqual(accessAttention(outage, { ...scope, roles: [role] }), [])
  }
})

test("the session method follows the sign-in and home tenant, with no guess for missing tenant data", async () => {
  const { accountMethod } = await import("./account-method.ts")
  const partner = "aaaaaaaa-0000-0000-0000-000000000001"
  const home = "bbbbbbbb-0000-0000-0000-000000000002"
  assert.equal(accountMethod(true, "customer", home, partner), "Your organisation's account")
  assert.equal(accountMethod(false, "customer", home, partner), undefined)
  assert.equal(accountMethod(false, null, home, partner), "Signed in as staff")
  assert.equal(accountMethod(false, null, partner, partner), "Signed in as staff")
  assert.equal(accountMethod(false, "customer", partner.toUpperCase(), partner), undefined)
  assert.equal(accountMethod(false, "customer", "", partner), undefined)
  assert.equal(accountMethod(false, "customer", home), undefined)
})

test("an open confirmation follows only the facts relevant to this customer and app", async () => {
  const { confirmationChanged } = await import("./access-requests.ts")
  const before = { ...customer, approved: 1, paused: false, enabled: true }
  const changed = (fields, clientId = "app") => confirmationChanged(before, "app", { clientId, customers: [
    { ...before, id: "another" }, { ...before, ...fields },
  ] })
  for (const change of [{ approved: 2 }, { enabled: false }, { paused: true }, { status: "suspended" }, { id: "gone" }])
    assert.equal(changed(change), true)
  assert.equal(changed({}, "replacement"), true)
  assert.equal(changed({ pending: 2 }), false)
})
