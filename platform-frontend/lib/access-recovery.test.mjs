import test from "node:test"
import assert from "node:assert/strict"
import { concerns, recoveryActions, roleTitle, serviceTitle, statusTitle } from "./access-recovery.ts"
import { storedAttention } from "./overview-attention.ts"
import { splitSilenced, preferenceId } from "./silenced-alerts.ts"
import { settingsLimit } from "./settings-access.ts"

const data = { state: "held", recordApplied: true, unmatched: [], customers: [{ fingerprint: "a" }, { fingerprint: "b" }] }
test("every current fingerprint needs its own review", () => {
  assert.equal(recoveryActions(data, ["a", "b"]).openAll, true)
  for (const list of [[], ["a"], ["a", "a"], ["a", "old"]]) assert.equal(recoveryActions(data, list).openAll, false)
})
test("a missing record or unresolved entry permits only individual review", () => {
  for (const change of [{ recordApplied: false }, { unmatched: ["guest"] }]) {
    const actions = recoveryActions({ ...data, ...change }, ["a", "b"])
    assert.ok(actions.individual && !actions.bulk && !actions.openAll)
  }
})
test("never offer to open while waiting, before checking, or with no pause", () => {
  for (const change of [{ state: "waiting" }, { needsCheck: true }, { state: "none" }]) {
    const actions = recoveryActions({ ...data, ...change }, ["a", "b"])
    assert.ok(!actions.individual && !actions.openAll)
  }
})
test("the recovery alert is restricted to administrators and cannot be silenced", () => {
  const alerts = roles => storedAttention({ readAt: "2026-01-01", accessPaused: true, customers: [] }, { variant: "admin", roles }).items
  assert.deepEqual(alerts(["Partner.DeviceOperator"]), [])
  const items = alerts(["Partner.Admin"])
  assert.equal(items.length, 1)
  assert.match(items[0].href, /customer-sign-in\/recovery$/)
  assert.equal(splitSilenced(items, { [preferenceId(items[0].id)]: null }).shown.length, 1)
})
test("the settings proxy guards all recovery actions", () => {
  for (const tail of ["", "/check", "/open-all", "/open/tenant"]) assert.ok(settingsLimit("https://example.test/api/v1/admin/access-recovery" + tail))
})
test("an empty general pause requires an applied record and no unmatched entries", () => {
  const empty = { ...data, customers: [] }
  assert.equal(recoveryActions(empty, []).openAll, true)
  for (const change of [{ recordApplied: false }, { unmatched: ["guest"] }, { needsCheck: true }])
    assert.equal(recoveryActions({ ...empty, ...change }, []).openAll, false)
})
test("unknown access state is actionable and cannot be silenced", () => {
  const result = storedAttention({ readAt: "2026-01-01", accessPaused: null, customers: [] }, { variant: "admin", roles: ["Partner.Admin"] })
  assert.match(result.items[0].text, /Access state could not be checked/)
  assert.ok(result.items[0].transient)
})
test("labels use existing names and retain unknown evidence", () => {
  assert.deepEqual(["autopilot", "licenses", "Other"].map(serviceTitle), ["Devices", "Licenses", "Other"])
  assert.deepEqual(["active", "suspended", "Other"].map(statusTitle), ["Active", "Suspended", "Other"])
  assert.deepEqual(["Customer.Viewer", "Customer.DeviceOperator", "Other"].map(roleTitle), ["Viewer", "Device operator", "Other"])
})
test("a customer shows entries for its tenant and conflicts for its ID", () => {
  const customer = { id: "ID-A", tenantId: "tenant-1" }
  assert.ok(concerns("TENANT-1 person p guest g", customer))
  assert.ok(concerns("tenant-1 customer id-b", customer))
  assert.ok(concerns("tenant-2 customer id-a", customer))
  assert.ok(concerns("not-a-tenant customer id-a", customer))
  assert.ok(!concerns("tenant-2 customer id-b", customer))
  assert.ok(!concerns("tenant-2 person p guest id-a", customer))
})
