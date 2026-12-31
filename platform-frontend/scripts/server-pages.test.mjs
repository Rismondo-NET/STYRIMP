import assert from "node:assert/strict"
import fs from "node:fs"
import test from "node:test"
import vm from "node:vm"
import ts from "typescript"
import * as datetime from "../lib/datetime.ts"

const ids = page => Array.from(page.items, row => row.id)

// Runs the list hook with a small stand-in for React, so that paging can be followed step by step.
function hook(options, answer) {
  const { outputText } = ts.transpileModule(fs.readFileSync(new URL("../components/inventory/useServerPages.ts", import.meta.url), "utf8"),
    { compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022 } })
  const state = []
  let slot = 0
  const effects = []
  const react = {
    useState: initial => { const at = slot++; state[at] ??= { value: initial }; return [state[at].value, next => { state[at].value = typeof next === "function" ? next(state[at].value) : next }] },
    useRef: initial => { const at = slot++; return state[at] ??= { current: initial } },
    useCallback: run => run,
    useEffect: run => effects.push(run),
  }
  const target = { addEventListener() {}, removeEventListener() {} }
  const exports = {}
  vm.runInNewContext(outputText, { exports, require: name => ({ react })[name], window: target, document: target, AbortController, URLSearchParams,
    setTimeout: run => run(), clearTimeout() {}, setInterval() {}, clearInterval() {} })
  const calls = []
  const send = async path => { calls.push(path); const body = answer(new URL(path, "http://x").searchParams); return { ok: true, status: 200, json: async () => body } }
  const render = () => { slot = 0; return exports.useServerPages("/list/page", "", send, options) }
  const settle = () => new Promise(resolve => setImmediate(resolve))
  render()
  return { render, calls, settle, start: async () => { effects[0](); await settle() } }
}

test("the first page keeps its own fields when later pages come, as the Orders list needs", async () => {
  const pages = {
    "": { items: [{ id: "r1" }, { id: "r2" }], total: 4, counts: { open: 4 }, linked: { id: "linked-request" }, types: ["renewal"], nextCursor: "c2" },
    c2: { items: [{ id: "r3" }, { id: "r4" }], total: 4, counts: { open: 4 }, linked: null, nextCursor: null },
  }
  const list = hook({ first: "requestId=linked-request" }, params => pages[params.get("cursor") ?? ""])
  await list.start()
  assert.match(list.calls[0], /requestId=linked-request/)
  assert.equal(list.render().page.linked.id, "linked-request")
  list.render().more()
  await list.settle()
  const page = list.render().page
  assert.deepEqual(ids(page), ["r1", "r2", "r3", "r4"])
  assert.equal(page.linked.id, "linked-request", "the second page does not replace the linked request")
  assert.deepEqual(Array.from(page.types), ["renewal"])
  assert.equal(page.nextCursor, null, "the cursor, the total and the counts follow the newest page")
  assert.doesNotMatch(list.calls[1], /requestId/, "the linked request is asked for once")
})

test("only the fields the caller names come from the newest page", async () => {
  const pages = {
    "": { items: [{ id: "a" }], total: 2, counts: {}, returnWindow: { syncedAt: "S", readAt: "t1" }, extra: "first", nextCursor: "c2" },
    c2: { items: [{ id: "b" }], total: 2, counts: {}, returnWindow: { syncedAt: "S", readAt: "t2" }, extra: "second", nextCursor: null },
  }
  const list = hook({ newest: page => ({ returnWindow: page.returnWindow }), generation: page => page.returnWindow.syncedAt }, params => pages[params.get("cursor") ?? ""])
  await list.start()
  list.render().more()
  await list.settle()
  const page = list.render().page
  assert.equal(page.returnWindow.readAt, "t2")
  assert.equal(page.extra, "first")
  assert.deepEqual(ids(page), ["a", "b"])
})

test("rows of two syncs never mix: a page of another sync restarts the read from the first page", async () => {
  let sync = "A"
  const rows = { A: [["a1", "a2"], ["a3"]], B: [["b1", "b2"], ["b3"]] }
  const answer = params => {
    const index = params.get("cursor") ? 1 : 0
    // The customer syncs again right after the first page was read.
    if (index === 1 && sync === "A") sync = "B"
    const set = index === 1 && sync === "B" && !params.get("cursor").startsWith("B") ? rows.B : rows[sync]
    return { items: set[index].map(id => ({ id })), total: 3, counts: {}, returnWindow: { syncNeeded: false, syncedAt: sync, readAt: "now" }, nextCursor: index === 0 ? sync + "2" : null }
  }
  const list = hook({ newest: page => ({ returnWindow: page.returnWindow }), generation: page => page.returnWindow.syncedAt }, answer)
  await list.start()
  assert.deepEqual(ids(list.render().page), ["a1", "a2"])
  list.render().more()
  await list.settle()
  const page = list.render().page
  assert.deepEqual(ids(page), ["b1", "b2", "b3"], "only rows of the new sync, read again up to the page that was asked for")
  assert.equal(page.returnWindow.syncedAt, "B")
  assert.equal(list.calls.filter(path => !path.includes("cursor")).length, 2, "the first page was read again")
})

test("a list that changes on every page ends in a failure instead of showing mixed rows", async () => {
  let turn = 0
  const answer = params => ({ items: [{ id: `row${turn}` }], total: 9, counts: {}, returnWindow: { syncedAt: `S${++turn}` }, nextCursor: params.get("cursor") ? null : "next" })
  const list = hook({ generation: page => page.returnWindow.syncedAt }, answer)
  await list.start()
  list.render().more()
  await list.settle()
  const read = list.render()
  assert.equal(read.failure, "more")
  assert.deepEqual(ids(read.page), ["row0"], "the rows already shown stay as they were")
})

test("the server clock moves on at once when a deadline passed before its timer could start", t => {
  t.mock.timers.enable({ apis: ["Date", "setTimeout"], now: 1_000_000 })
  const { outputText } = ts.transpileModule(fs.readFileSync(new URL("../lib/server-clock.ts", import.meta.url), "utf8"),
    { compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022 } })
  let state, effect
  const react = {
    useState: initial => { state ??= { value: initial() }; return [state.value, next => { state.value = typeof next === "function" ? next(state.value) : next }] },
    useEffect: run => { effect = run },
  }
  const target = { addEventListener() {}, removeEventListener() {} }
  const exports = {}
  vm.runInNewContext(outputText, { exports, require: () => react, window: target, document: target, Date, setTimeout, clearTimeout })
  const server = Date.parse("2027-01-01T12:00:00Z")
  const now = () => exports.useServerNow(new Date(server).toISOString(), [server + 10], 3_600_000)
  assert.equal(now(), server)
  t.mock.timers.tick(25)
  effect()
  t.mock.timers.tick(1)
  assert.ok(now() >= server + 10)
  // Back opens the page again with the same answer. Its time goes on.
  state = undefined
  t.mock.timers.tick(5000)
  assert.equal(now(), server + 5026)
  // An answer that was long on its way does not open a deadline again, not even after Back. A newer one moves the time on.
  const at = readAt => { exports.useServerNow(readAt, [], 0); return exports.useServerNow(readAt, [], 0) }
  for (const delay of [3000, 121_000]) {
    t.mock.timers.tick(delay)
    const late = new Date(server + delay / 1000).toISOString()
    const expected = server + Date.now() - 1_000_000
    assert.equal(at(late), expected)
    state = undefined
    assert.equal(at(late), expected)
  }
  assert.equal(at(new Date(server + 500_000).toISOString()), server + 500_000)
  // Without an answer it is the browser's clock, which never counts for the server.
  assert.equal(at(undefined), Date.now())
})

test("the server's time comes with each answer, and the sender stays the same", async () => {
  const { outputText } = ts.transpileModule(fs.readFileSync(new URL("../lib/server-clock.ts", import.meta.url), "utf8"),
    { compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022 } })
  let time, kept
  const react = { useState: () => [time, next => { time = next }],
    useCallback: (run, needs) => { if (!kept || kept.needs.some((need, i) => need !== needs[i])) kept = { run, needs }; return kept.run } }
  const exports = {}
  vm.runInNewContext(outputText, { exports, require: name => name === "react" ? react : datetime, Date })
  const send = async date => ({ headers: new Headers(date ? { date } : {}) })
  const [, read] = exports.useAnswerTime(send)
  assert.equal(exports.useAnswerTime(send)[1], read, "a new render keeps the sender, or the list would load without end")
  await read("Fri, 01 Jan 2027 12:00:05 GMT")
  await read("")
  assert.equal(time, "2027-01-01T12:00:05.999Z")
})
