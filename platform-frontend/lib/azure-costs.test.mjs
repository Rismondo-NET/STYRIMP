import test from "node:test"
import assert from "node:assert/strict"
import { canLoadCosts, dailyBars } from "./azure-costs.ts"

test("usage needs both permissions and both enabled areas", () => {
  const roles = ["Customer.Viewer", "Customer.BillingReader"]
  assert.ok(canLoadCosts(roles, true, true))
  for (const role of roles) assert.equal(canLoadCosts([role], true, true), false)
  assert.equal(canLoadCosts(roles, true, false), false)
  assert.equal(canLoadCosts(["Customer.Admin"], false, true), false)
  assert.ok(canLoadCosts(["Partner.Admin"], false, false))
  assert.equal(canLoadCosts(["Partner.DeviceOperator"], true, true), false)
})

test("credits extend below zero and free days have no bar", () => {
  assert.deepEqual(dailyBars([-1, 0, 3]), { zero: 75, bars: [{ y: 75, height: 25 }, { y: 75, height: 0 }, { y: 0, height: 75 }] })
  assert.equal(dailyBars([0]).bars[0].height, 0)
})
