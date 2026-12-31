import test from "node:test"
import assert from "node:assert/strict"
import { registrationDrafts as store } from "./registration-drafts.ts"

const draft = (label, extra) => ({ label, target: "", name: "", mode: "serial", reuse: true, rows: [], unknown: false, retryAt: 0, ...extra })
const listeners = new Set()
globalThis.window = { addEventListener: (_, listener) => listeners.add(listener), removeEventListener: (_, listener) => listeners.delete(listener) }

test("an unsent registration stays with its customer and user and warns before a reload", () => {
  store.keep("north:alex", draft("Office"))
  assert.equal(store.get("north:alex").draft.label, "Office")
  assert.equal(store.get("south:alex"), undefined)
  assert.equal(store.get("north:sam"), undefined)
  assert.equal(listeners.size, 1)
  let changes = 0
  const unsubscribe = store.subscribe(() => changes++)
  store.keep("north:alex", { ...store.get("north:alex").draft })
  assert.equal(changes, 0, "an unchanged draft tells nobody")
  store.keep("north:alex", undefined)
  assert.equal(changes, 1)
  assert.equal(listeners.size, 0)
  unsubscribe()
})

test("a request owns the draft until it is answered", () => {
  const settle = store.send("north:alex", draft("Office"))
  store.keep("north:alex", draft("Edited"))
  store.keep("north:alex", undefined)
  assert.equal(store.get("north:alex").draft.label, "Office")
  assert.ok(store.get("north:alex").sending)
  settle({ result: { id: "op", summary: "Office · 1 device", completed: false } })
  assert.equal(store.get("north:alex").sending, undefined)
  assert.equal(store.get("north:alex").answer.result.id, "op")
  assert.equal(listeners.size, 0, "nothing is lost by a reload after acceptance")
  store.keep("north:alex", draft("Stale"))
  assert.equal(store.get("north:alex").draft, undefined, "the unread answer comes first")
  store.read("north:alex")
  assert.equal(store.get("north:alex"), undefined)
})

test("sign-out and another user drop everything, and a late answer changes nothing", () => {
  store.forUser("alex")
  const before = store.session()
  const late = store.send("north:alex", draft("Office"))
  store.clear()
  assert.equal(store.session(), before + 1)
  assert.equal(store.get("north:alex"), undefined)
  assert.equal(listeners.size, 0)
  store.keep("north:alex", draft("Newer"))
  late({ draft: draft("Office", { unknown: true }) })
  assert.equal(store.get("north:alex").draft.label, "Newer")
  store.forUser("alex")
  assert.ok(store.get("north:alex"))
  store.forUser("sam")
  assert.equal(store.get("north:alex"), undefined)
})
