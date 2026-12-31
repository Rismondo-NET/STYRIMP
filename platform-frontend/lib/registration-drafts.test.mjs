import test from "node:test"
import assert from "node:assert/strict"
import { registrationDrafts } from "./registration-drafts.ts"

test("an unsent registration stays with its customer and user and warns before a reload", () => {
  const listeners = new Set()
  globalThis.window = { addEventListener: (_, listener) => listeners.add(listener), removeEventListener: (_, listener) => listeners.delete(listener) }
  try {
    registrationDrafts.keep("north:alex", { label: "Office", rows: [] })
    assert.equal(registrationDrafts.get("north:alex").label, "Office")
    assert.equal(registrationDrafts.get("south:alex"), undefined)
    assert.equal(registrationDrafts.get("north:sam"), undefined)
    assert.equal(listeners.size, 1)
    registrationDrafts.keep("south:alex", { label: "Field", rows: [] })
    registrationDrafts.keep("north:alex", undefined)
    assert.equal(registrationDrafts.get("north:alex"), undefined)
    assert.equal(listeners.size, 1, "another draft is still open")
    registrationDrafts.keep("south:alex", undefined)
    assert.equal(listeners.size, 0)
  } finally { delete globalThis.window }
})
