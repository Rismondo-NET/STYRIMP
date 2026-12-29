import assert from "node:assert/strict"
import test from "node:test"
import { awaitsApproval, activeSubscriptions, isOpenLicenseRequest, recentDevices, registrationHealth } from "./dashboard-data.ts"

const device = (id, date, overrides = {}) => ({ id, uploadedDate: date, hardwareHashPresent: true, productKeyPresent: false, serialNumber: id, manufacturer: "Example OEM", model: "Example model", ...overrides })
const response = items => ({ items, totalCount: items.length, hasMore: false })

test("recent devices are the newest five across inventory and unknown upload times come last", () => {
  const items = Array.from({ length: 8 }, (_, i) => device(String(i), `2026-09-${String(i + 1).padStart(2, "0")}T10:00:00Z`))
  items.unshift(device("unknown", null), device("invalid", "invalid"))
  assert.deepEqual(recentDevices(response(items)).map(item => item.id), ["7", "6", "5", "4", "3"])
  assert.equal(items[0].id, "unknown")
})

test("registration health explains serial-number identification and missing identities", () => {
  assert.equal(registrationHealth(null), "Registration health unavailable")
  assert.equal(registrationHealth(response([])), "No devices yet")
  assert.equal(registrationHealth(response([device("1", null)])), "1 device · all registered")
  assert.equal(registrationHealth(response([device("1", null, { hardwareHashPresent: false }), device("2", null, { hardwareHashPresent: false, manufacturer: null })])), "2 devices · 1 identified only by serial number, manufacturer and model; 1 with identity not returned")
  assert.equal(registrationHealth(response(Array.from({ length: 16 }, (_, i) => device(String(i), null, { hardwareHashPresent: i >= 3 })))), "16 devices · 3 identified only by serial number, manufacturer and model")
})

test("incomplete and saved inventory never claims health for the full inventory", () => {
  const data = response([device("1", null)])
  for (const partial of [{ hasMore: true }, { unavailableDeviceGroups: [{}] }, { items: [device("1", null, { snapshotSyncedAt: "2026-09-30T12:00:00Z" })] }]) {
    assert.equal(registrationHealth({ ...data, ...partial, totalCount: 100 }), "Of 1 loaded devices · all registered")
  }
})

test("active subscription ranking excludes ended and suspended subscriptions and retains unknown seats", () => {
  const items = [{ id: "a", status: "active", quantity: 12 }, { id: "b", status: " ACTIVE ", quantity: 100 }, { id: "c", status: "deleted", quantity: 1000 }, { id: "d", status: "suspended", quantity: 2000 }, { id: "e", status: "active", quantity: null }]
  assert.deepEqual(activeSubscriptions(items).map(item => item.id), ["b", "a", "e"])
  assert.equal(items[0].id, "a")
})

test("open requests follow the license workbench statuses", () => {
  for (const status of ["executed", "success", "failed", "error", "cancelled", "canceled", "rejected", "completed", " Completed_locally "]) assert.equal(isOpenLicenseRequest({ status }), false, status)
  for (const status of ["pending_approval", "draft", "blocked_provider_writes_disabled", "approved"]) assert.equal(isOpenLicenseRequest({ status }), true, status)
})

test("legacy waiting states are decidable but an approved request has already been reviewed", () => {
  for (const status of ["pending_approval", "draft", "pending_confirmation", "blocked_provider_writes_disabled"]) assert.ok(awaitsApproval({ status }))
  for (const status of ["approved", "executed", "cancelled", "rejected"]) assert.equal(awaitsApproval({ status }), false)
})
