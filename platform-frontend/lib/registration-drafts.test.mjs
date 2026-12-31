import test, { mock } from "node:test"
import assert from "node:assert/strict"
import { answerLimit, registrationDrafts as store } from "./registration-drafts.ts"

const draft = (label, extra) => ({ label, target: "", name: "", mode: "serial", reuse: true, rows: [], unknown: false, retryAt: 0, ...extra })
const events = new Map()
globalThis.window = {
  addEventListener: (type, listener) => events.set(type, (events.get(type) ?? new Set()).add(listener)),
  removeEventListener: (type, listener) => events.get(type)?.delete(listener),
}
const fire = type => events.get(type)?.forEach(listener => listener({}))
const warns = () => Boolean(events.get("beforeunload")?.size)
mock.timers.enable({ apis: ["setTimeout"] })
const keep = (key, value) => store.keep(store.session(), key, value)
const send = (key, value) => store.send(store.session(), key, value)
const arrives = () => new Promise(done => setImmediate(() => setImmediate(done)))

test("an unsent registration stays with its customer and user and warns before a reload", () => {
  keep("north:alex", draft("Office"))
  assert.equal(store.get("north:alex").draft.label, "Office")
  assert.equal(store.get("south:alex"), undefined)
  assert.equal(store.get("north:sam"), undefined)
  assert.ok(warns())
  let changes = 0
  const unsubscribe = store.subscribe(() => changes++)
  keep("north:alex", { ...store.get("north:alex").draft })
  assert.equal(changes, 0, "an unchanged draft tells nobody")
  keep("north:alex", undefined)
  assert.equal(changes, 1)
  assert.ok(!warns())
  unsubscribe()
})

test("a request owns the draft until it is answered", () => {
  const settle = send("north:alex", draft("Office"))
  keep("north:alex", draft("Edited"))
  keep("north:alex", undefined)
  assert.equal(store.get("north:alex").draft.label, "Office")
  assert.ok(store.get("north:alex").sending)
  settle({ result: { id: "op", summary: "Office · 1 device", completed: false } })
  assert.ok(!store.get("north:alex").sending)
  assert.equal(store.get("north:alex").answer.result.id, "op")
  assert.ok(!warns(), "nothing is lost by a reload after acceptance")
  keep("north:alex", draft("Stale"))
  assert.equal(store.get("north:alex").draft, undefined, "the unread answer comes first")
  store.read(store.session(), "north:alex")
  assert.equal(store.get("north:alex"), undefined)
})

test("an editor from before a sign-out writes nothing, and a late answer changes nothing", () => {
  store.forUser("alex")
  const before = store.session()
  keep("north:alex", draft("Office"))
  const late = send("north:alex", draft("Office"))
  store.clear()
  assert.equal(store.session(), before + 1)
  store.keep(before, "north:alex", draft("Office"))
  assert.equal(store.send(before, "north:alex", draft("Office")), undefined)
  assert.equal(store.get("north:alex"), undefined)
  late({ draft: draft("Office", { unknown: true }) })
  assert.equal(store.get("north:alex"), undefined)
  assert.ok(!warns())
  keep("north:alex", draft("Newer"))
  late({})
  assert.equal(store.get("north:alex").draft.label, "Newer")
  store.forUser("sam")
  assert.equal(store.get("north:alex"), undefined)
})

test("without an answer in time the draft is locked, and only its own late answer counts", () => {
  const first = send("north:sam", draft("Office"))
  mock.timers.tick(answerLimit - 1)
  assert.ok(store.get("north:sam").sending)
  mock.timers.tick(1)
  let entry = store.get("north:sam")
  assert.ok(!entry.sending && entry.draft.unknown && entry.answer)
  store.read(store.session(), "north:sam")
  first({ result: { id: "late", summary: "", completed: false } })
  assert.equal(store.get("north:sam").answer.result.id, "late")
  store.read(store.session(), "north:sam")

  // Unlocked by a person: the old request has no say any more.
  const second = send("north:sam", draft("Office"))
  mock.timers.tick(answerLimit)
  store.read(store.session(), "north:sam")
  keep("north:sam", draft("Unlocked"))
  second({})
  assert.equal(store.get("north:sam").draft.label, "Unlocked")

  // Sent again: only the newer request counts.
  keep("north:sam", undefined)
  const old = send("north:sam", draft("Office"))
  mock.timers.tick(answerLimit)
  store.read(store.session(), "north:sam")
  keep("north:sam", draft("Unlocked"))
  const newer = send("north:sam", draft("Again"))
  old({})
  assert.ok(store.get("north:sam").sending)
  newer({})
  assert.equal(store.get("north:sam").draft, undefined)
  store.clear()
})

test("an expired sign-in hides the drafts until the server confirms the same person", async () => {
  const unsubscribe = store.subscribe(() => {})
  store.clear()
  keep("north:sam", draft("Office"))
  let me = () => new Response(null, { status: 401 })
  const real = globalThis.fetch
  globalThis.fetch = async () => me()
  try {
    const before = store.session()
    fire("styrimp:sign-in-ended")
    assert.equal(store.get("north:sam"), undefined)
    assert.equal(store.hidden(), true)
    keep("north:sam", undefined)
    store.keep(before, "north:sam", draft("Stale"))
    assert.equal(send("north:sam", draft("Office")), undefined)
    fire("focus")
    await arrives()
    assert.equal(store.get("north:sam"), undefined, "unconfirmed")
    store.forUser("sam")
    await arrives()
    assert.equal(store.get("north:sam"), undefined, "a page's own user id confirms nothing")
    me = () => Response.json({ userId: "sam" })
    fire("focus")
    await arrives()
    assert.equal(store.get("north:sam").draft.label, "Office")
    assert.equal(store.hidden(), false)

    fire("styrimp:sign-in-ended")
    me = () => Response.json({ userId: "someone-else" })
    fire("focus")
    await arrives()
    me = () => Response.json({ userId: "sam" })
    assert.equal(store.get("north:sam"), undefined)
    assert.ok(!warns())
  } finally {
    globalThis.fetch = real
    unsubscribe()
  }
})

test("a sign-out reaches every tab and says nothing but that", async () => {
  const unsubscribe = store.subscribe(() => {})
  const other = new BroadcastChannel("styrimp-sign-out")
  const heard = []
  other.onmessage = ({ data }) => heard.push(data)
  try {
    keep("north:sam", draft("Office"))
    other.postMessage("signed-out")
    for (let i = 0; i < 100 && store.get("north:sam"); i++) await arrives()
    assert.equal(store.get("north:sam"), undefined)
    store.clear()
    for (let i = 0; i < 100 && !heard.length; i++) await arrives()
    assert.deepEqual(heard, ["signed-out"])
  } finally {
    other.close()
    unsubscribe()
  }
})
