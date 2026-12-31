import test from "node:test"
import assert from "node:assert/strict"
import { usageDemo } from "../components/preview/azure-costs.ts"
import { dailyBars, forecastMethod, forecastReason, reportSubscriptions, usageCsv } from "./azure-costs.ts"

test("the CSV exports just the filtered subscription while the chooser retains both", () => {
  const data = { subscriptionId: "a", month: "2026-11", lastSyncedAt: "2026-11-20", dataThrough: "2026-11-19", currency: "EUR", total: 3,
    subscriptions: [{ id: "a", name: "First", total: 3 }, { id: "b", name: "Second", total: 4 }], days: [], services: [] }
  const csv = usageCsv(data, false)
  assert.match(csv, /First/)
  assert.doesNotMatch(csv, /Second/)
  assert.equal(data.subscriptions.length, 2)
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

test("the current report explains its UTC sample, month length and reliability", () => {
  const report = usageDemo(null, true, false, false)
  const { forecast } = report
  const method = forecastMethod(forecast)
  assert.match(method, /01\.12\.2026 to 20\.12\.2026 \(20 UTC days\) × 31 days/)
  assert.match(method, /two days before/)
  assert.match(method, /one-off/)
  assert.equal(forecastReason(forecast.reason), null)
  assert.equal(forecast.cost, report.days.slice(0, 20).reduce((sum, day) => sum + day.cost, 0) * 31 / 20)
  assert.match(forecastMethod({ through: "2028-02-26", monthDays: 29 }), /26 UTC days\) × 29 days/)
})

test("subscription forecasts follow the selected scope and never expose partner figures in the portal", () => {
  const partner = usageDemo(null, true, false, false)
  const portal = usageDemo(null, false, false, false)
  assert.equal(portal.forecast.total, partner.forecast.total)
  assert.doesNotMatch(JSON.stringify(portal), /cost|margin|markup/i)
  for (const sub of portal.subscriptions) {
    const filtered = usageDemo(null, false, false, false, sub.id)
    assert.equal(reportSubscriptions(filtered).length, 1)
    assert.deepEqual(filtered.forecast, sub.forecast)
    assert.doesNotMatch(JSON.stringify(filtered), /cost|margin|markup/i)
  }
  assert.equal(usageCsv(portal, false), usageCsv({ ...portal, forecast: undefined }, false))
})

test("past and empty reports have no projection and missing forecasts say why", () => {
  assert.equal(usageDemo("2026-11", true, false, false).forecast, undefined)
  assert.equal(usageDemo(null, false, true, false).forecast, undefined)
  const stale = usageDemo(null, true, false, true)
  assert.equal(stale.forecast.total, null)
  assert.equal(stale.forecast.cost, undefined)
  assert.equal(forecastMethod(stale.forecast), null)
  assert.ok(stale.subscriptions.every(item => !item.forecast))
  for (const [reason, match] of Object.entries({ stale: /out of date/, failed: /failed/, off: /off/, unpriced: /Pricing/,
    partial: /start of the month/, gap: /missing/, tooEarly: /seven/ })) {
    assert.match(forecastReason(reason), match)
  }
})
