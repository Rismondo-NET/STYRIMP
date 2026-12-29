import assert from "node:assert/strict"
import test from "node:test"
import { formatDate, formatDateTime, parseDate, viennaTime } from "./datetime.ts"

test("dates are shown in Vienna whatever the browser uses", () => {
  assert.equal(formatDate("2026-12-27T23:30:00Z"), "28.12.2026")
  assert.equal(formatDateTime("2026-07-01T10:05:00Z"), "01.07.2026, 12:05")
  for (const value of [null, undefined, "", "bad"]) assert.equal(formatDate(value), "—")
})

test("typed dates must exist", () => {
  assert.equal(parseDate("28.12.2026"), "2026-12-28")
  assert.equal(parseDate(" 1.2.2026 "), "2026-02-01")
  for (const text of ["", "12/28/2026", "31.02.2026", "2026-12-28", "28.13.2026"]) assert.equal(parseDate(text), null)
})

test("Vienna days follow daylight saving", () => {
  assert.equal(viennaTime("2026-12-28"), "2026-12-27T23:00:00.000Z")
  assert.equal(viennaTime("2026-07-01", "14:30"), "2026-07-01T12:30:00.000Z")
  // The clocks change on 29 March and 25 October 2026.
  assert.deepEqual([viennaTime("2026-03-29"), viennaTime("2026-03-29", "00:00", 1)], ["2026-03-28T23:00:00.000Z", "2026-03-29T22:00:00.000Z"])
  assert.deepEqual([viennaTime("2026-10-25"), viennaTime("2026-10-25", "00:00", 1)], ["2026-10-24T22:00:00.000Z", "2026-10-25T23:00:00.000Z"])
})
