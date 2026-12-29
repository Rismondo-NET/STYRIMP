import assert from "node:assert/strict"
import test from "node:test"
import { deviceSyncFailed, licenseSyncFailed, matchesCustomer, switchModule, visibleModules } from "./customers.ts"

test("a sync counts as failed only until a later one succeeds", () => {
  assert.equal(deviceSyncFailed({}), false)
  assert.equal(deviceSyncFailed({ autopilotPartnerCenterLastFailedAt: "2026-01-01T00:00:00Z" }), true)
  assert.equal(deviceSyncFailed({ autopilotPartnerCenterLastFailedAt: "2026-01-01T00:00:00Z", autopilotPartnerCenterLastSyncedAt: "2026-01-02T00:00:00Z" }), false)
  assert.equal(licenseSyncFailed({ licensesLastSyncStatus: " Failed " }), true)
  assert.equal(licenseSyncFailed({ licensesLastSyncStatus: "success" }), false)
})

test("modules keep one order and unknown ones are not shown", () => {
  assert.deepEqual(visibleModules(["Costs", "legacy", "autopilot"]), ["autopilot", "costs"])
  assert.deepEqual(visibleModules(undefined), [])
})

test("one switch keeps the other modules and drops names the API refuses", () => {
  assert.deepEqual(switchModule(["catalog", "Costs", "autopilot"], "azure-costs", true), ["autopilot", "costs", "azure-costs"])
  assert.deepEqual(switchModule(["catalog", "Costs", "autopilot"], "costs", false), ["autopilot"])
})

test("customer filters combine tenant or name with ordering, either sync and saved access", () => {
  const row = { name: "Example", tenantId: "ABC", allowedModules: ["Costs"], licensesCommerceMode: "view_only",
    licensesSyncEnabled: true, autopilotPartnerCenterSyncEnabled: false, licensesLastSyncStatus: "failed" }
  assert.ok(matchesCustomer(row, " abc ", "view_only", "failed", "costs"))
  assert.ok(matchesCustomer(row, "example", "", "off", ""))
  assert.ok(!matchesCustomer(row, "", "self_service", "", ""))
  assert.ok(!matchesCustomer(row, "", "", "", "azure-costs"))
  assert.ok(!matchesCustomer({ ...row, licensesLastSyncStatus: "success" }, "", "", "failed", ""))
})
