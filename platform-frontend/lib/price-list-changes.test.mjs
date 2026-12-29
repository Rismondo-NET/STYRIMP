import test from "node:test"
import assert from "node:assert/strict"
import { amount, comparisonPath, previewComparison } from "./price-list-changes.ts"

test("comparison pins the reviewed upload and encodes a literal search", () => {
  assert.equal(comparisonPath("new", { against: "before", kind: "added", search: " A&B + ", page: 2 }),
    "/lists/new/changes?page=2&against=before&kind=added&search=A%26B+%2B")
  assert.equal(comparisonPath("active", { kind: "", search: " ", page: 1 }), "/lists/active/changes?page=1")
})

test("whole-term changes preserve precision and distinguish zero from absent", () => {
  assert.equal(amount(null), "—")
  assert.equal(amount(0), "0,00")
  assert.equal(amount(0.00000001, true), "+0,00000001")
  assert.equal(amount(-1.5, true), "-1,50")
})

test("preview pages filtered changes without altering summary counts", () => {
  const rows = Array.from({ length: 52 }, (_, i) => ({
    kind: i ? "added" : "removed", productTitle: "Nimbus", skuTitle: "Basic", offer: { skuId: String(i), productId: "A" },
  }))
  const filters = { page: 2, kind: "added", search: "NIM" }
  const result = previewComparison("AT", rows, filters)
  assert.equal(result.total, 51)
  assert.equal(result.totals.removed, 1)
  assert.deepEqual(result.items, [rows[51]])
  assert.equal(previewComparison("DE", rows, filters).comparable, false)
})
