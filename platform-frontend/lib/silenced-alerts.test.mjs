import assert from "node:assert/strict"
import test from "node:test"
import { storedAttention } from "./overview-attention.ts"
import { applyChange, loadSilenced, preferenceId, readSilenced, splitSilenced } from "./silenced-alerts.ts"

const scope = { variant: "admin", roles: ["Partner.Admin"], customerId: "c1" }
const alerts = (licenses, id = "c1") => storedAttention({ readAt: "2026-12-28T04:00:00Z", customers: [{ id, name: "Example", status: "active", devices: null,
  licenses: { hasSubscriptions: true, licensesSyncEnabled: true, licensesLastSyncSuccessAt: "2026-04-20T02:41:00Z", suspended: 0, waiting: 0, ...licenses } }] }, { ...scope, customerId: id }).items

test("a silenced alert returns when its condition changes, and other customers are not affected", () => {
  const silenced = readSilenced(JSON.stringify({ [alerts({ waiting: 2 })[0].id]: null, [alerts()[0].id]: null }))
  const shown = (items) => splitSilenced(items, silenced).shown.length
  assert.equal(shown(alerts({ waiting: 2 })), 0)
  assert.equal(shown(alerts({ waiting: 3 })), 1)
  assert.equal(shown(alerts({ licensesLastSyncStatus: "failed" })), 1)
  // Synced once and out of date again is a new problem.
  assert.equal(shown(alerts({ licensesLastSyncSuccessAt: "2026-12-01T02:41:00Z" })), 1)
  assert.equal(shown(alerts({ waiting: 2 }, "c2")), 2)
})

test("a new request or suspension is a new alert although the count is the same", () => {
  const first = { licensesLastSyncSuccessAt: "2026-12-28T03:00:00Z", waiting: 1, newestWaitingAt: "2026-12-01T08:00:00Z", toOrder: 1, newestApprovedAt: "2026-12-01T09:00:00Z", suspended: 2, suspendedIds: ["b", "a"] }
  const silenced = readSilenced(JSON.stringify(Object.fromEntries(alerts(first).map((item) => [item.id, null]))))
  const shown = (change) => splitSilenced(alerts({ ...first, ...change }), silenced).shown.length
  assert.equal(shown({ suspendedIds: ["a", "b"] }), 0)
  for (const change of [{ newestWaitingAt: "2026-12-02T08:00:00Z" }, { newestApprovedAt: "2026-12-02T09:00:00Z" }, { suspendedIds: ["a", "c"] }]) assert.equal(shown(change), 1)
})

test("only a failed read cannot be silenced", () => {
  assert.deepEqual(alerts({ waiting: null, licensesLastSyncStatus: "failed" }).map((item) => Boolean(item.transient)), [true, false])
})

test("a time limit ends, and damaged storage hides nothing", () => {
  assert.deepEqual(readSilenced('{"a":100,"b":300,"c":null}', 200), { b: 300, c: null })
  for (const text of [null, "", "{", "[1]", "null", '{"a":"later","b":true}', '{"a":1e100}', '{"a":9000000000000}']) assert.deepEqual(readSilenced(text), {})
  assert.equal(splitSilenced([{ id: "constructor" }], {}).shown.length, 1)
})

test("invalid legacy IDs cannot hide transient alerts and long conditions have bounded stable IDs", () => {
  const items = [{ id: "access", transient: true }, { id: "c:suspended:" + "a,".repeat(500) }]
  const id = preferenceId(items[1].id)
  assert.ok(id.length <= 512)
  assert.deepEqual(readSilenced(JSON.stringify({ [items[1].id]: null })), { [id]: null })
  assert.notEqual(id, preferenceId(items[1].id + "b"))
  const prior = readSilenced(JSON.stringify({ access: null, "bad/id": null, "": null, [id]: null }))
  assert.deepEqual(prior, { access: null, [id]: null })
  assert.deepEqual(splitSilenced(items, prior), { shown: [items[0]], hidden: [items[1]] })
  const pending = applyChange(prior, { id })
  assert.deepEqual(pending, { access: null })
  assert.deepEqual(prior, { access: null, [id]: null })
  assert.deepEqual(applyChange(pending, { id, until: null }), prior)
})

test("migration uploads only this user's valid browser preferences, keeps the key on failure and runs once", async t => {
  const previous = Object.getOwnPropertyDescriptor(globalThis, "localStorage")
  const entries = new Map([["styrimp-silenced-one", JSON.stringify({ "c:sync": null, old: 1, "bad/id": null })],
    ["styrimp-silenced-two", "{}"]])
  Object.defineProperty(globalThis, "localStorage", {
    configurable: true, value: { getItem: key => entries.get(key) ?? null, removeItem: key => entries.delete(key) },
  })
  t.after(() => {
    if (previous) Object.defineProperty(globalThis, "localStorage", previous)
    else delete globalThis.localStorage
  })
  const calls = []
  t.mock.method(globalThis, "fetch", async (path, options) => {
    assert.equal(path, "/api/v1/attention/silenced")
    calls.push(options.method)
    if (options.method === "PUT") assert.deepEqual(JSON.parse(options.body), [{ alertId: "c:sync", until: null }])
    if (calls.length === 1) return new Response(null, { status: 503 })
    return Response.json([{ alertId: "c:sync", until: null }])
  })
  await assert.rejects(loadSilenced("one"))
  assert.ok(entries.has("styrimp-silenced-one"))
  assert.deepEqual(await loadSilenced("one"), { "c:sync": null })
  assert.deepEqual([...entries.keys()], ["styrimp-silenced-two"])
  assert.deepEqual(await loadSilenced("one"), { "c:sync": null })
  assert.deepEqual(calls, ["PUT", "PUT", "GET"])
})
