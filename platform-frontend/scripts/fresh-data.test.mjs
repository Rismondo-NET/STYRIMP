import assert from "node:assert/strict"
import fs from "node:fs"
import test from "node:test"
import vm from "node:vm"
import ts from "typescript"

function load(path, modules, globals = {}) {
  const { outputText } = ts.transpileModule(fs.readFileSync(new URL(`../lib/${path}.ts`, import.meta.url), "utf8"),
    { compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022 } })
  const exports = {}
  vm.runInNewContext(outputText, { exports, require: name => modules[name], encodeURIComponent, Date, ...globals })
  return exports
}

test("Overview reads the live device list once per minute, and never without access", async t => {
  t.mock.timers.enable({ apis: ["Date"], now: 1_000_000 })
  let live = 0
  let stored = { items: [], totalCount: 0, syncedAt: "2026-12-01T00:00:00Z", automatic: false }
  class InternalApiError extends Error {}
  const { loadOverview } = load("overview-loader", {
    "@/lib/autopilot-data": load("autopilot-data", {}),
    "@/lib/internal-api": { InternalApiError, fetchInternalJson: async path => {
      if (path.endsWith("/devices/overview")) { if (!stored) throw new InternalApiError("No access."); return stored }
      if (path.includes("/autopilot/devices?")) { live++; return { items: [{}], totalCount: 1, hasMore: false } }
      return []
    } },
  }, { Date })
  const devices = async (customerId = "c1") => (await loadOverview({ audience: "customer", customerId, licensesEnabled: false, azureEnabled: false, autopilotEnabled: true })).devices
  const partner = await loadOverview({ audience: "partner", customerId: "c1", licensesEnabled: false })
  assert.equal(partner.devices.data, stored)
  assert.equal(live, 0)
  assert.equal((await devices()).data.totalCount, 1)
  await devices()
  assert.equal(live, 1)
  await devices("c2")
  assert.equal(live, 2)
  t.mock.timers.tick(61_000)
  await devices()
  assert.equal(live, 3)
  stored = null
  assert.equal((await devices()).error, "No access.")
  assert.equal(live, 3)
  stored = { items: [], totalCount: 0, syncedAt: "2026-12-01T00:00:00Z", automatic: true }
  assert.equal((await devices()).data.totalCount, 0)
  assert.equal(live, 3)
})

test("Overview fetches a fresh first page when a device cursor expires", async () => {
  const calls = []
  const internal = load("internal-api", { "next/headers": { headers: () => new Headers() },
    "./session-ended": { signInEnded: () => false } }, {
    Error, process: { env: {} }, fetch: async url => {
      const { pathname, searchParams } = new URL(url)
      if (pathname.endsWith("/devices/overview")) return Response.json({ automatic: false })
      if (!pathname.endsWith("/autopilot/devices")) return Response.json([])
      const cursor = searchParams.get("cursor")
      calls.push(cursor)
      if (cursor === "expired") return Response.json({ error: { code: "DEVICE_LIST_EXPIRED" } }, { status: 409 })
      if (calls.length === 1) return Response.json({ items: [{ id: "removed" }], totalCount: 2, nextCursor: "expired", hasMore: true })
      return Response.json({ items: [{ id: "current" }], totalCount: 1, hasMore: false })
    },
  })
  const { loadOverview } = load("overview-loader", {
    "@/lib/autopilot-data": load("autopilot-data", {}, { Error }),
    "@/lib/internal-api": internal,
  })
  const { devices } = await loadOverview({ audience: "customer", customerId: "c1", licensesEnabled: false })
  assert.deepEqual(calls, [null, "expired", null])
  assert.equal(devices.error, null)
  assert.deepEqual(Array.from(devices.data.items, row => row.id), ["current"])
})

test("an older list answer never replaces a request that was just saved", async () => {
  const state = []
  let slot = 0
  const effects = []
  const answers = []
  const react = {
    useState: initial => { const at = slot++; state[at] ??= { value: initial }; return [state[at].value, next => { state[at].value = typeof next === "function" ? next(state[at].value) : next }] },
    useRef: initial => { const at = slot++; return state[at] ??= { current: initial } },
    useCallback: run => run,
    useEffect: run => effects.push(run),
  }
  const target = { addEventListener() {}, removeEventListener() {} }
  const { useServerPages: serverPages } = load("../components/inventory/useServerPages", { react },
    { window: target, document: target, AbortController, URLSearchParams, setTimeout: run => run(), clearTimeout() {}, setInterval() {}, clearInterval() {} })
  const send = () => new Promise(resolve => answers.push(id => resolve({ ok: true, json: async () => ({ items: [{ id }] }) })))
  const render = () => { slot = 0; return serverPages("/actions/page", "", send) }
  const list = render()
  effects[0]()
  const refresh = list.refresh()
  answers[1]("new")
  await refresh
  answers[0]("old")
  await new Promise(resolve => setImmediate(resolve))
  assert.deepEqual(Array.from(render().page.items, row => row.id), ["new"])
  for (const status of [503, 401, 403]) {
    const read = () => Promise.resolve({ ok: false, status, json: async () => ({}) })
    slot = 0
    await serverPages("/actions/page", "", read).retry()
    assert.equal(render().denied, status !== 503)
    assert.equal(render().page?.items[0]?.id, status === 503 ? "new" : undefined)
    const reload = render().refresh()
    answers.at(-1)("new")
    await reload
    assert.equal(render().denied, false)
  }
})
