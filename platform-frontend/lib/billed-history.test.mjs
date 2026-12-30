import assert from "node:assert/strict"
import test from "node:test"
import {
  chosenMonths, comparable, differenceText, historyPath, historyRows, monthOption, monthStatus, quantityText, sideText, validChoice,
} from "./billed-history.ts"

const month = (value, state = "data", extra = {}) => ({ month: value, state, invoices: state === "none" ? 0 : 2, unverified: state === "unverified" ? 2 : 0, currencies: state === "data" ? ["EUR"] : [], soFar: false, ...extra })
const side = (amount, lines = 1, quantity = null) => ({ amount, lines, credit: 0, creditLines: 0, change: 0, changeLines: 0, quantity })

test("an address asks for both months or none, two different months, the earlier one first", () => {
  assert.deepEqual(chosenMonths({}), { from: undefined, to: undefined, invalid: false })
  const now = new Date("2026-12-30T12:00:00Z")
  for (const [from, to] of [["2026-10", "2026-11"], ["2025-01", "2026-12"]])
    assert.deepEqual(chosenMonths({ from, to }, now), { from, to, invalid: false })
  assert.deepEqual(chosenMonths({ from: "2026-10", to: "2026-11" }, now), { from: "2026-10", to: "2026-11", invalid: false })
  for (const bad of [{ from: "2026-10" }, { to: "2026-10" }, { from: "2026-11", to: "2026-11" }, { from: "2026-11", to: "2026-10" },
    { from: "2026-13", to: "2026-14" }, { from: "2026-10-01", to: "2026-11-01" }, { from: "x", to: "y" },
    // Before the 24 kept months, and after the current one.
    { from: "2024-12", to: "2026-11" }, { from: "2026-12", to: "2027-01" }])
    assert.deepEqual(chosenMonths(bad, now), { from: undefined, to: undefined, invalid: true }, JSON.stringify(bad))
  assert.ok(validChoice("2026-01") && !validChoice("2026-1") && !validChoice(undefined))
})

test("the route path carries the customer and, only when both are given, the months", () => {
  assert.equal(historyPath("c1"), "/api/v1/admin/billing/partner-invoices/customers/c1/history")
  assert.equal(historyPath("c1", "2026-10", "2026-11"), "/api/v1/admin/billing/partner-invoices/customers/c1/history?from=2026-10&to=2026-11")
  assert.equal(historyPath("c1", "2026-10"), "/api/v1/admin/billing/partner-invoices/customers/c1/history")
})

test("a month without a verified invoice is No data and is never shown as zero", () => {
  assert.equal(sideText(null, "EUR"), "No data")
  assert.equal(sideText(side(0, 0), "EUR"), "Not billed")
  assert.match(sideText(side(0.5), "EUR"), /0,50/)
  assert.equal(quantityText(null), "No data")
  assert.equal(quantityText(side(1)), "—")
  assert.equal(quantityText(side(1, 1, 12)), "12")
  assert.equal(differenceText(null, "EUR"), "No data")
  assert.match(differenceText(12, "EUR"), /^\+/)
  assert.doesNotMatch(differenceText(-12, "EUR"), /^\+/)
})

test("each month says what it has and what is left out", () => {
  assert.match(monthStatus(month("2026-09", "none")), /^09\.2026: No data/)
  assert.match(monthStatus(month("2026-10", "unverified")), /Not verified\. 2 invoices imported but not matched.*left out/)
  assert.match(monthStatus(month("2026-11", "data", { invoices: 3, unverified: 1, currencies: ["EUR", "USD"] })), /2 verified invoices in EUR, USD\. 1 more invoice not verified and left out/)
  assert.match(monthStatus(month("2026-12", "data", { soFar: true })), /may not all be issued yet/)
  assert.equal(monthOption(month("2026-12", "data", { soFar: true })), "12.2026 (so far) · Has data")
  assert.equal(monthOption(month("2026-09", "none")), "09.2026 · No data")
})

test("two months compare only when both have verified invoices", () => {
  const months = [month("2026-09", "none"), month("2026-10", "unverified"), month("2026-11"), month("2026-12")]
  assert.equal(comparable({ from: "2026-11", to: "2026-12", months }), true)
  assert.equal(comparable({ from: "2026-10", to: "2026-12", months }), false)
  assert.equal(comparable({ from: "2026-09", to: "2026-12", months }), false)
  assert.equal(comparable({ from: null, to: null, months }), false)
})

test("rows get a stable identity of currency, billing, product and position", () => {
  const row = { currency: "EUR", frequency: "monthly", productId: "P1", skuId: "1", productName: "", skuName: "", from: null, to: null, difference: null }
  const [first, second] = historyRows({ rows: [row, { ...row, currency: "USD" }] })
  assert.notEqual(first.id, second.id)
  assert.equal(first.name, "P1")
})
