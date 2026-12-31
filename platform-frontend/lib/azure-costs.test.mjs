import test from "node:test"
import assert from "node:assert/strict"
import { usageDemo } from "../components/preview/azure-costs.ts"
import { dailyBars, forecastCoverage, forecastMethod, forecastReason, reportSubscriptions, usageCsv } from "./azure-costs.ts"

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
  assert.match(method, /01\.12\.2026 to 20\.12\.2026 \(UTC\)/)
  assert.match(method, /remaining 11 days/)
  assert.match(method, /two or more sample days/)
  assert.match(method, /two days before/)
  assert.match(method, /one-off/)
  assert.equal(forecastReason(forecast.reason), null)
  assert.equal(forecast.cost, report.days.slice(0, 20).reduce((sum, day) => sum + day.cost, 0) * 31 / 20)
  const leap = { from: "2028-02-03", through: "2028-02-26", monthDays: 29 }
  assert.equal(forecastMethod(leap), null)
  assert.match(forecastMethod({ ...leap, total: 0 }), /remaining 3 days/)
  assert.match(forecastCoverage(leap, true), /This subscription.*03.02.2028/)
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
    tooEarly: /10.02.2028/ })) {
    assert.match(forecastReason(reason, "2028-02"), match)
  }
})

test("gaps count as zero and short histories keep their recorded amount in the total", () => {
  for (const admin of [true, false]) {
    const preview = (state, id) => usageDemo(null, admin, false, false, id, 10, state)
    const gap = preview("gap")
    const id = gap.subscriptions[1].id
    const filtered = preview("gap", id)
    assert.equal(filtered.days.length, 20)
    assert.equal(filtered.forecast.missingDays, 2)
    assert.equal(filtered.forecast.total, 245.52)
    assert.match(forecastCoverage(gap.forecast, false), /2 days without recorded usage/)
    assert.match(forecastCoverage(filtered.forecast, true), /This subscription.*2 days/)
    assert.ok(gap.forecast.total >= gap.total)
    const recent = preview("new-subscription")
    const short = preview("new-subscription", id)
    assert.equal(short.forecast.withoutProjection, 1)
    assert.equal(short.forecast.total, short.total)
    assert.equal(short.days.length, 5)
    assert.match(forecastCoverage(short.forecast, true), /first usage this month is too recent.*Only the amount so far/)
    assert.match(forecastCoverage(recent.forecast, false), /1 subscription at the amount so far.*too recent for a projection/)
    assert.equal(recent.forecast.total, recent.subscriptions[0].forecast.total + short.total)
    if (!admin) assert.doesNotMatch(JSON.stringify([gap, filtered, recent, short]), /cost|margin|markup/i)
  }
})
