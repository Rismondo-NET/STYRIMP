import assert from "node:assert/strict"
import test from "node:test"
import {
  apiFilters, changeRows, checkRows, closedMonths, comparisonCounts, csvPath, customerName, importRequest, invoiceHref, invoiceState,
  lineFilters, nameIndex, signed, tabHref, validMonth, validNumber,
} from "./partner-invoices.ts"

const tenant = "00000000-0000-4000-8000-000000000101"
const customer = "00000000-0000-4000-8000-000000000011"
const names = nameIndex([{ id: customer, name: "Contoso Retail", tenantId: tenant }])
const now = new Date("2026-12-30T09:00:00Z")

test("an invoice is checked or not verified, nothing in between", () => {
  assert.equal(invoiceState({ complete: true }), "Checked against Microsoft's list")
  assert.equal(invoiceState({ complete: false }), "Not verified")
})

test("invoice numbers follow the rule of the API", () => {
  for (const ok of ["G0100001", "INV-FIC-202611A", "a_b-9", "9".repeat(80)]) assert.ok(validNumber(ok), ok)
  for (const bad of ["", "-start", "_x", "a b", "a/b", "a.b", "é1", "9".repeat(81)]) assert.ok(!validNumber(bad), bad)
})

test("closed months come from the invoices, are never the running month and stop after 24 months", () => {
  const list = ["2026-12-05", "2026-11-05", "2026-11-09", "2026-10-31", "2024-12-20", "2025-01-03"].map(invoiceDate => ({ invoiceDate }))
  assert.deepEqual(closedMonths(list, now), ["2026-11-01", "2026-10-01", "2025-01-01"])
  assert.deepEqual(closedMonths([], now), [])
  assert.ok(validMonth("2026-11-01") && !validMonth("2026-11-02") && !validMonth("2026-13-01") && !validMonth(undefined))
})

test("line filters keep only what the API accepts and a mistyped address shows every line", () => {
  assert.deepEqual(lineFilters({}), { page: 1, customer: undefined, tenant: undefined, subscription: undefined, chargeType: undefined })
  assert.equal(lineFilters({ page: "3" }).page, 3)
  for (const page of ["0", "-1", "1.5", "x", "15001"]) assert.equal(lineFilters({ page }).page, 1, page)
  assert.equal(lineFilters({ customer: "cust-1", tenant: "x" }).customer, undefined)
  assert.equal(lineFilters({ customer, tenant }).tenant, tenant)
  assert.equal(lineFilters({ chargeType: "  cyclecharge " }).chargeType, "cyclecharge")
  assert.equal(lineFilters({ subscription: "a\nb" }).subscription, undefined)
})

test("filters travel in the names of the API and the export ignores the page", () => {
  const filters = { page: 3, customer, tenant, subscription: "sub 1", chargeType: "new" }
  assert.equal(apiFilters(filters).toString(), `page=3&customerId=${customer}&tenantId=${tenant}&subscriptionId=sub+1&chargeType=new`)
  assert.equal(apiFilters({ page: 1 }).toString(), "")
  assert.equal(csvPath("INV-1", { page: 4, chargeType: "new" }), "/api/v1/admin/billing/partner-invoices/INV-1/csv?chargeType=new")
  assert.equal(csvPath("INV-1", { page: 2 }), "/api/v1/admin/billing/partner-invoices/INV-1/csv")
})

test("addresses keep the customer scope and the filters of the console", () => {
  assert.equal(tabHref("customerId=c1", { view: "unusual" }), "?customerId=c1&tab=invoices&view=unusual")
  assert.equal(tabHref(""), "?tab=invoices")
  assert.equal(invoiceHref("INV-1", "lines", { page: 2, tenant, chargeType: "new" }, "customerId=c1"), `?customerId=c1&tab=invoices&invoice=INV-1&page=2&tenant=${tenant}&chargeType=new`)
  assert.equal(invoiceHref("INV-1", "comparison", { page: 2 }), "?tab=invoices&invoice=INV-1&part=comparison")
})

test("a manual import needs a plain number and a real date in the last 24 months", () => {
  assert.deepEqual(importRequest(" INV-1 ", "28.11.2026", 7, now).body, { revision: 7, invoiceNumber: "INV-1", invoiceDate: "2026-11-28" })
  assert.match(importRequest("a b", "28.11.2026", 7, now).error, /invoice number/)
  assert.match(importRequest("INV-1", "2026-11-28", 7, now).error, /DD\.MM\.YYYY/)
  assert.match(importRequest("INV-1", "31.02.2026", 7, now).error, /DD\.MM\.YYYY/)
  assert.match(importRequest("INV-1", "31.12.2026", 7, now).error, /24 months/)
  assert.match(importRequest("INV-1", "31.12.2024", 7, now).error, /24 months/)
  assert.ok(importRequest("INV-1", "01.01.2025", 7, now).body)
})

test("a customer is found by id or by tenant and never guessed", () => {
  assert.equal(customerName(names, customer), "Contoso Retail")
  assert.equal(customerName(names, null, tenant.toUpperCase()), "Contoso Retail")
  assert.equal(customerName(names, null, "00000000-0000-4000-8000-000000000199"), "Unknown customer · 00000000")
  assert.equal(customerName(names, null), "Unknown customer")
})

test("differences show their direction and missing amounts stay empty", () => {
  assert.match(signed(12.5, "EUR"), /^\+/)
  assert.match(signed(-12.5, "EUR"), /^[-−]/)
  assert.equal(signed(0, "EUR").startsWith("+"), false)
  assert.equal(signed(null, "EUR"), "—")
})

test("the comparison is counted per subscription and keeps the customer result", () => {
  const sub = (result, id) => ({ subscriptionId: id, result, billed: 1, expected: 1, delta: 0, tax: 0, tolerance: 0, reason: "" })
  const report = { invoiceNumber: "I", currency: "EUR", result: "cannotCheck", reason: "", customers: [
    { tenantId: tenant, result: "difference", reason: "r", subscriptions: [sub("match", "a"), sub("difference", "b")] },
    { tenantId: "00000000-0000-4000-8000-000000000199", result: "cannotCheck", reason: "x", subscriptions: [sub("cannotCheck", "")] },
  ] }
  assert.deepEqual(comparisonCounts(report), { match: 1, difference: 1, cannotCheck: 1 })
  const rows = checkRows(report, names)
  assert.deepEqual(rows.map(row => [row.customer, row.result, row.customerResult]), [
    ["Contoso Retail", "match", "difference"], ["Contoso Retail", "difference", "difference"], ["Unknown customer · 00000000", "cannotCheck", "cannotCheck"]])
  assert.equal(new Set(rows.map(row => row.id)).size, 3)
})

test("an unusual change says whether cost, seats or both changed", () => {
  const alert = { current: 2, median: 1, delta: 1, reason: "r" }
  const change = { customerId: customer, tenantId: tenant, currency: "EUR", baseline: null, contributions: [], lines: [] }
  const rows = changeRows({ complete: true, reason: "", changes: [{ ...change, cost: alert, seats: null }, { ...change, tenantId: "t2", cost: alert, seats: alert }, { ...change, tenantId: "t3", cost: null, seats: alert }] }, names)
  assert.deepEqual(rows.map(row => row.what), ["Cost", "Cost and seats", "Seats"])
  assert.equal(new Set(rows.map(row => row.id)).size, 3)
})
