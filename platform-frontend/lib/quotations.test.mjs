import assert from "node:assert/strict"
import test from "node:test"
import { previewOptions } from "./estimate-pdf.ts"
import { buildNavigation } from "./navigation.ts"
import { quotationAmount, quotationLimit, quotationInput, quotationPath, quotationState, postQuotation } from "./quotations.ts"

test("quotation drafts send only offer keys, quantities and document settings", async t => {
  const lines = previewOptions("", 3).options
  t.mock.method(globalThis, "fetch", async (path, init) => {
    assert.equal(path, "/api/v1/admin/customers/example/quotations")
    assert.equal(init.method, "POST")
    assert.deepEqual(JSON.parse(init.body), { items: lines.map(l => l.item), validDays: 14, note: "Hello", currency: "EUR" })
    return Response.json({ message: "Prices changed." }, { status: 409 })
  })
  await assert.rejects(postQuotation(quotationPath("example", true), quotationInput(lines, 14, "Hello", "EUR")), /Prices changed/)
  assert.equal(quotationPath("a/b", false), "/api/v1/customers/a%2Fb/quotations")
})

test("the proxy limits quotation bodies like the API", () => {
  const base = "/api/v1/admin/customers/a/quotations"
  for (const path of [base, base + "/", base + "/1/edit", base.toUpperCase().replace("/API/V1", "/api/v1") + "/1/EDIT"]) assert.equal(quotationLimit(path), 128 * 1024, path)
  for (const path of [base + "/1/send", base + "/1/convert", "/api/v1/customers/a/quotations/1/accept"]) assert.equal(quotationLimit(path), 8192, path)
  for (const path of ["/api/v1/admin/customers/a", base + "x", "/x" + base]) assert.equal(quotationLimit(path), 0, path)
})

test("quotation amounts keep cents even beyond safe integers", () => {
  assert.equal(quotationAmount("12345678901234567.89", "EUR"), "12 345 678 901 234 567,89 EUR")
  assert.equal(quotationState({ status: "accepted", expired: true }), "expired")
  assert.equal(quotationState({ status: "accepted", expired: true, convertedAt: "2026-12-30" }), "accepted")
  assert.equal(quotationState({ status: "withdrawn", expired: true }), "withdrawn")
})

test("quotation navigation follows prices independently of billing and orders", () => {
  for (const role of ["Customer.Admin", "Customer.Viewer", "Customer.LicenseManager", "Customer.BillingReader", "Customer.DeviceOperator"]) {
    for (const pricesEnabled of [true, false]) {
      const nav = buildNavigation({ variant: "customer", roles: [role], pricesEnabled, autopilotEnabled: false })
      const links = nav.flatMap(g => g.items.map(i => i.href))
      const read = pricesEnabled && ["Customer.Admin", "Customer.Viewer", "Customer.LicenseManager"].includes(role)
      assert.equal(links.includes("/quotations"), read)
      if (read) assert.ok(links.includes("/activity"))
    }
  }
})
