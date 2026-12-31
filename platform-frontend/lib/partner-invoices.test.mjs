import assert from "node:assert/strict"
import test from "node:test"
import {
  apiFilters, changeRows, chargeLabel, chargeOptions, chargeWord, checkRows, closedMonths, comparisonCounts, csvPath, customerName, importRequest, invoiceHref, invoiceState, invoiceVariant,
  lineFilters, nameIndex, price, signed, tabHref, validMonth, validNumber, exactSigned, extraCopyNote, mismatchNote, mismatchOf, syncLabel,
} from "./partner-invoices.ts"

const tenant = "00000000-0000-4000-8000-000000000101"
const customer = "00000000-0000-4000-8000-000000000011"
const names = nameIndex([{ id: customer, name: "Contoso Retail", tenantId: tenant }])
const now = new Date("2026-12-30T09:00:00Z")

test("an invoice is checked or not verified, nothing in between", () => {
  assert.equal(invoiceState({ complete: true }), "Checked against Microsoft's list")
  assert.equal(invoiceState({ complete: false }), "Not verified")
})

test("a mismatch shows the listed amount, the sum of the lines and the exact difference", () => {
  const invoice = { complete: false, currency: "EUR", listedAmount: "20.01", lineSum: "20", comparedSum: "total", difference: "0.01" }
  assert.equal(invoiceState(invoice), "Not verified")
  assert.deepEqual(mismatchOf(invoice), { wasVerified: false, listedAmount: "20.01", lineSum: "20", difference: "0.01", sumLabel: "Sum of the lines with tax" })
  assert.equal(mismatchOf({ ...invoice, comparedSum: "subtotal" }).sumLabel, "Sum of the lines before tax")
  // Verified, or without a listed amount: nothing to compare, and never a zero in its place.
  for (const other of [{ ...invoice, complete: true }, { ...invoice, listedAmount: null }, { complete: false }])
    assert.equal(mismatchOf(other), null)
  assert.match(exactSigned("0.01", "EUR"), /^\+\u2060€\s0,01$/)
  assert.match(exactSigned("-0.01", "EUR"), /^-\u2060€\s0,01$/)
  assert.match(exactSigned("0.0000001", "USD"), /0,0000001$/)
  assert.match(exactSigned("4980", "EUR"), /4\.980,00$/)
})

test("verified lines that are kept show their amount, also without a difference", () => {
  const kept = { complete: false, wasVerified: true, currency: "EUR", listedAmount: "21", lineSum: "20", comparedSum: "total", difference: "1" }
  assert.deepEqual(mismatchOf(kept), { wasVerified: true, listedAmount: "21", lineSum: "20", difference: "1", sumLabel: "Verified sum of the lines with tax" })
  const relisted = { ...kept, listedAmount: null, difference: null }
  assert.deepEqual(mismatchOf(relisted), { wasVerified: true, listedAmount: null, lineSum: "20", difference: null, sumLabel: "Verified sum of the lines with tax" })
  assert.match(mismatchNote(kept), /^not verified, difference \+\u2060€\s1,00\. Microsoft's list changed after its lines were verified/)
  assert.match(mismatchNote(relisted), /^not verified\. Microsoft's list changed/)
})

test("a second spelling of a number is shown as an extra copy, not as a mismatch", () => {
  const row = { complete: false, copyOf: "Case-1", currency: "EUR", wasVerified: true, listedAmount: "21", lineSum: "20", difference: "1" }
  assert.equal(invoiceState(row), "Extra copy")
  assert.equal(invoiceState({ ...row, complete: true }), "Extra copy")
  assert.equal(invoiceVariant({ ...row, complete: true }), "neutral")
  assert.equal(invoiceVariant(row), "neutral")
  assert.equal(invoiceVariant({ complete: true }), "success")
  assert.equal(mismatchOf(row), null)
  assert.match(extraCopyNote("Case-1"), /second copy of invoice Case-1.*not counted/)
})

test("a nonzero difference never reads as zero and keeps every digit", () => {
  for (const [value, ending] of [["0.0000000000001", "0,0000000000001"], ["0.0000000000000000000000000001", "0,0000000000000000000000000001"],
    ["-9999.9999999999999999999999999999", "999,9999999999999999999999999999"], ["4000000.000000000001", ",000000000001"]]) {
    const shown = exactSigned(value, "EUR")
    assert.ok(shown.endsWith(ending), shown)
    // The sign stays on the line of its number.
    assert.equal(shown.startsWith(value.startsWith("-") ? "-\u2060€" : "+\u2060€"), true, shown)
  }
  assert.match(exactSigned("0", "EUR"), /^€\s0,00$/)
})

test("a stored mismatch is shown neither as a failure nor as up to date", () => {
  const mismatches = [{ invoiceNumber: "I", currency: "EUR", difference: "0.01" }]
  assert.equal(syncLabel({ state: "ok", mismatches }), "Not verified")
  assert.equal(syncLabel({ state: "never", mismatches }), "Not verified")
  assert.equal(syncLabel({ state: "failed", mismatches }), "Import failed")
  assert.equal(syncLabel({ state: "running", mismatches }), "Importing")
  assert.equal(syncLabel({ state: "ok", mismatches: [] }), "Up to date")
  assert.equal(syncLabel({ state: "ok" }), "Up to date")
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
  assert.deepEqual(lineFilters({}), { customer: undefined, tenant: undefined, subscription: undefined, chargeType: undefined })
  assert.equal("page" in lineFilters({ page: "3" }), false)
  assert.equal(lineFilters({ customer: "cust-1", tenant: "x" }).customer, undefined)
  assert.equal(lineFilters({ customer, tenant }).tenant, tenant)
  assert.equal(lineFilters({ chargeType: "  cyclecharge " }).chargeType, "cyclecharge")
  assert.equal(lineFilters({ subscription: "a\nb" }).subscription, undefined)
})

test("filters travel in the names of the API and the export carries no page", () => {
  const filters = { customer, tenant, subscription: "sub 1", chargeType: "new" }
  assert.equal(apiFilters(filters).toString(), `customerId=${customer}&tenantId=${tenant}&subscriptionId=sub+1&chargeType=new`)
  assert.equal(apiFilters(filters, 3).toString(), `page=3&customerId=${customer}&tenantId=${tenant}&subscriptionId=sub+1&chargeType=new`)
  assert.equal(apiFilters({}, 1).toString(), "")
  assert.equal(csvPath("INV-1", { chargeType: "cycleCharge" }), "/api/v1/admin/billing/partner-invoices/INV-1/csv?chargeType=cycleCharge")
  assert.equal(csvPath("INV-1", {}), "/api/v1/admin/billing/partner-invoices/INV-1/csv")
})

test("charge types read in plain words and keep Microsoft's word beside them", () => {
  assert.equal(chargeLabel("cycleCharge"), "Billing period charge")
  assert.equal(chargeLabel("cyclecharge"), "Billing period charge")
  assert.equal(chargeLabel("cancelImmediate"), "Cancellation")
  assert.equal(chargeLabel("new"), "New purchase")
  assert.equal(chargeLabel("FictionalSurcharge"), "FictionalSurcharge")
  assert.equal(chargeWord("cycleCharge"), "cycleCharge")
  assert.equal(chargeWord("FictionalSurcharge"), "")
})

test("the charge type filter offers the known types, the spellings seen and the selected value", () => {
  const options = chargeOptions(["cyclecharge", "FictionalSurcharge"], "convert")
  const value = type => options.find(option => option.value === type)
  assert.ok(value("cyclecharge") && !value("cycleCharge"), "the spelling seen on the lines wins")
  assert.equal(value("renew").label, "Renewal")
  assert.equal(value("FictionalSurcharge").label, "FictionalSurcharge")
  assert.equal(value("convert").label, "Conversion")
  assert.ok(value("cancelImmediate") && value("customerCredit"))
  assert.equal(new Set(options.map(option => option.value)).size, options.length)
  assert.ok(chargeOptions([], "other word").some(option => option.value === "other word"))
})

test("addresses keep the customer scope and the filters of the console", () => {
  assert.equal(tabHref("customerId=c1", { view: "unusual" }), "?customerId=c1&tab=invoices&view=unusual")
  assert.equal(tabHref(""), "?tab=invoices")
  assert.equal(invoiceHref("INV-1", "lines", { tenant, chargeType: "new" }, "customerId=c1"), `?customerId=c1&tab=invoices&invoice=INV-1&tenant=${tenant}&chargeType=new`)
  assert.equal(invoiceHref("INV-1", "comparison", {}), "?tab=invoices&invoice=INV-1&part=comparison")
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


test("one charge option per meaning keeps the selected spelling and unsafe currencies never reach Intl", () => {
  const options = chargeOptions(["CycleCharge", "cycleCharge"], "CYCLECHARGE")
  assert.deepEqual(options.filter(x => x.label === "Billing period charge").map(x => x.value), ["CYCLECHARGE"])
  assert.equal(price(1, "bad!"), "—")
  assert.match(price(1, "EUR"), /€/)
})
