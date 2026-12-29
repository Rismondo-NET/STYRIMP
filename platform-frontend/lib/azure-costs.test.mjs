import test from "node:test"
import assert from "node:assert/strict"
import { canLoadCosts, dailyBars, usageCsv } from "./azure-costs.ts"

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

test("exported credits stay numbers, names cannot become formulas and customers get no cost", () => {
  const line = { name: "=1+1", id: null, total: -3.5, cost: -3 }
  const data = { month: "2026-11", months: [], dataThrough: "2026-11-30", lastSyncedAt: "2026-12-01T04:00:00Z", stale: true, currency: "EUR", total: -3.5, cost: -3,
    markupPercent: 10, previousTotal: null, days: [], subscriptions: [], services: [line] }
  assert.match(usageCsv(data, true), /"'=1\+1","",-3,10,-3\.5$/)
  assert.match(usageCsv(data, false), /"'=1\+1","",-3\.5$/)
  assert.match(usageCsv(data, false), /"Provisional","2026-12-01"/)
  assert.doesNotMatch(usageCsv(data, false), /cost|markup/i)
})
