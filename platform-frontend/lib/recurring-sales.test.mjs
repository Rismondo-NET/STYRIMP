import assert from "node:assert/strict"
import test from "node:test"
import { sampleSales } from "../components/preview/recurring-sales.ts"
import { amount, missing, rate, salesCsv, salesRows } from "./recurring-sales.ts"

const customers = [{ name: "@Example", id: "first" }, { name: "Example Two", id: "second" }]

test("each currency and cycle has a distinct row and a missing price flags only its own cycle", () => {
  const report = sampleSales(customers)
  const monthly = report.totals[1]
  report.customers[0].totals = [...report.totals, { ...monthly, currency: "GBP" }]
  const rows = salesRows(report)
  assert.deepEqual(rows.map(r => r.period), ["Annual · EUR", "Monthly · EUR", "Monthly · GBP", "No active subscriptions"])
  assert.equal(new Set(rows.map(r => r.id)).size, rows.length)
  assert.deepEqual(rows.map(r => r.state), ["Priced", "Incomplete", "Incomplete", "No subscriptions"])
  assert.deepEqual(rows.map(missing), ["0", "1", "1", "0"])
  assert.equal(rows[0].inventory, "6 h ago")
  assert.equal(rate(monthly), "11,11 %")
  assert.match(amount(monthly, "partnerCost"), /240,00/)
})

test("missing amounts and unknown inventory differ from zero, failed reads retain the last successful age", () => {
  const [unread] = salesRows(sampleSales(customers, "unsynced"))
  assert.equal(unread.inventory, "Never synced")
  assert.equal(unread.state, "Incomplete")
  assert.equal(missing(unread), "—")
  assert.equal(amount(unread.total, "sellingPrice"), "—")
  const [failed] = salesRows(sampleSales(customers, "failed"))
  assert.equal(failed.inventory, "6 h ago · Sync failed")
  assert.equal(failed.state, "Incomplete", "a fully priced cycle stays unconfirmed with an outdated inventory")
  const [future] = salesRows({ ...sampleSales(customers), asOf: "2026-12-27T01:00:00Z" })
  assert.equal(future.inventory, "Out of date")
  assert.equal(rate({ ...failed.total, marginPercent: null }), "—")
  assert.equal(rate({ ...failed.total, marginPercent: 0 }), "0 %")
  assert.match(amount({ ...failed.total, margin: 0 }, "margin"), /0,00/)
})

test("CSV follows the matching row and column order, preserves scope and protects spreadsheet cells", () => {
  const report = sampleSales(customers)
  const rows = salesRows(report)
  const [header, monthly, annual, extra] = salesCsv([rows[1], rows[0]], ["name", "margin", "sellingPrice"], report.asOf).split("\r\n")
  assert.match(header, /^"Customer","Margin","Selling price","Currency","Billing cycle"/)
  assert.doesNotMatch(header, /Partner cost/)
  assert.match(monthly, /^"'@Example",30,270,"EUR","Monthly","Incomplete",1,/)
  assert.match(annual, /^"'@Example",90,810,"EUR","Annual","Priced",1,/)
  assert.match(annual, /27\.12\.2026, 10:00/)
  assert.equal(extra, undefined)
  const unsynced = salesRows(sampleSales(customers, "unsynced"))
  assert.match(salesCsv(unsynced, ["name", "sellingPrice", "unpriced"], report.asOf), /"'@Example","","","","","Incomplete",""/)
})
