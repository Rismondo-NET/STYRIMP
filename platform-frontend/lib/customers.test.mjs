import assert from "node:assert/strict"
import test from "node:test"
import { deviceSyncFailed, licenseSyncFailed, visibleModules } from "./customers.ts"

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
