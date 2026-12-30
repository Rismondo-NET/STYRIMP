import test from "node:test"
import assert from "node:assert/strict"
import { change, spokenChange, seats, totals } from "./seat-comparison.ts"

test("Only a confirmed absence says Not present. An observed zero stays visible.", () => {
  assert.equal(seats({ state: "absent", quantity: 0 }), "Not present")
  assert.equal(seats({ state: "present", quantity: 0 }), "0")
  assert.equal(seats({ state: "unknown", quantity: null }), "Unknown")
})

test("Seat changes include direction and words without relying on colour", () => {
  assert.deepEqual([4, -2, 0, null].map(change), ["+4", "−2", "No change", "Unknown"])
  assert.deepEqual([4, -2].map(spokenChange), ["4 more", "2 fewer"])
})

test("One unknown row hides all totals and counts once even if both months are unknown", () => {
  const known = { before: { quantity: 0 }, after: { quantity: 2 }, delta: 2 }
  assert.deepEqual(totals([known, known]), { before: 0, after: 4, delta: 4, unknown: 0 })
  assert.deepEqual(totals([known, { before: { quantity: null }, after: { quantity: null }, delta: null }]), { unknown: 1 })
})
