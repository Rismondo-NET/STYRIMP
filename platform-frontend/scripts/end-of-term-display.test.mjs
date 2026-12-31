import assert from "node:assert/strict"
import fs from "node:fs"
import { createRequire } from "node:module"
import test from "node:test"
import ts from "typescript"
import * as datetime from "../lib/datetime.ts"
import * as seats from "../lib/reducible-seats.ts"
import * as serverClock from "../lib/server-clock.ts"

const require = createRequire(import.meta.url)
const { createElement } = require("react")
const { renderToStaticMarkup } = require("react-dom/server")

/** The real component with everything it does not need left empty. `internals` names what the test renders. */
function load(path, internals, modules = {}) {
  const source = fs.readFileSync(new URL(path, import.meta.url), "utf8") + `\nexport const internals = { ${internals} }`
  const { outputText } = ts.transpileModule(source, { compilerOptions: { module: ts.ModuleKind.CommonJS, jsx: ts.JsxEmit.ReactJSX, target: ts.ScriptTarget.ES2022 } })
  const known = { react: require("react"), "react/jsx-runtime": require("react/jsx-runtime"), "@/lib/reducible-seats": seats,
    "@/lib/server-clock": serverClock, "@/lib/datetime": datetime, ...modules }
  const compiled = { exports: {} }
  new Function("require", "exports", "module", outputText)(name => known[name] ?? {}, compiled.exports, compiled)
  return compiled.exports.internals
}

const inventory = (modules) => load("../components/licenses/SubscriptionInventory.tsx", "TermResult, StoredTermLine", modules)
const { readSeats } = load("../components/licenses/useReducibleSeats.ts", "readSeats")

const start = Date.parse("2027-01-10T12:00:00Z")
const stored = { state: "cancel", readAt: "2027-01-10T08:00:00Z" }
const base = "/api/v1/admin/customers/c1/licenses/subscriptions"
const text = (component, props) => renderToStaticMarkup(createElement(component, props)).replace(/<[^>]*>/g, " ")

/** The planner cell, the drawer and the line of the ordinary list for one subscription. */
function views({ TermResult, StoredTermLine }, id, report, extra = {}) {
  const props = { stored, path: `${base}/${id}/reducible-seats`, readAt: new Date(Date.now()).toISOString(), now: Date.now(), preview: false, ...extra }
  return {
    planner: text(TermResult, { ...props, report }),
    drawer: text(TermResult, { ...props, report, details: true }),
    list: text(StoredTermLine, props),
  }
}

async function live(t, id, status, body) {
  t.mock.method(globalThis, "fetch", async () => new Response(body ? JSON.stringify(body) : "", { status, headers: { date: new Date(Date.now()).toUTCString() } }))
  const answer = await readSeats(`${base}/${id}/reducible-seats`, id, new AbortController().signal)
  return answer.report && seats.receivedSeats(answer.report, answer.serverDate, Date.now())
}

for (const status of [409, 502]) {
  test(`after a live read fails with ${status} no view brings the older stored value back`, async t => {
    const id = `failed-${status}`
    t.mock.timers.enable({ apis: ["Date"], now: start })
    assert.match(views(inventory(), id, undefined).list, /Cancels at term end/)
    const report = await live(t, id, status)
    for (const view of Object.values(views(inventory(), id, report))) assert.doesNotMatch(view, /Cancels at term end/)

    // The two-minute report has expired, and the drawer can be opened again.
    t.mock.timers.tick(121_000)
    for (const later of [report ?? seats.notChecked, seats.notChecked, undefined]) {
      for (const view of Object.values(views(inventory(), id, later))) {
        assert.doesNotMatch(view, /Cancels at term end/)
        assert.match(view, /Unknown[\s\S]*Could not be read 10\.01\.2027, 13:00/)
      }
    }

    // A newer successful read ends it, from this page or from the list.
    const newer = { state: "renew", readAt: new Date(Date.now() + 1000).toISOString() }
    assert.match(views(inventory(), id, undefined, { stored: newer }).list, /Renews/)
    t.mock.timers.tick(60_000)
    await live(t, id, 200, { subscriptionId: id, readAt: new Date(Date.now()).toISOString(), endOfTerm: { state: "extended" }, reported: false, total: null, windows: [] })
    assert.match(views(inventory(), id, undefined).list, /Extended service term/)
  })
}

test("a live read before the last sync does not speak for the term after it", async t => {
  const id = "synced"
  t.mock.timers.enable({ apis: ["Date"], now: start })
  await live(t, id, 200, { subscriptionId: id, readAt: new Date(start).toISOString(), endOfTerm: { state: "renew" }, reported: false, total: null, windows: [] })
  assert.match(views(inventory(), id, undefined).list, /Renews/)
  const after = { syncedAt: new Date(start + 60_000).toISOString(), stored: { state: "unknown", readAt: stored.readAt } }
  assert.doesNotMatch(views(inventory(), id, undefined, after).list, /Renews/)
})

test("48 hours end by the server's clock, without a live read, after a skipped one and after an expired one", t => {
  t.mock.timers.enable({ apis: ["Date"], now: start })
  let serverNow = start
  const asked = []
  const components = inventory({ "@/lib/server-clock": { ...serverClock, useServerNow: (readAt, instants) => { asked.push(...instants); return serverNow } } })
  const expired = { readAt: stored.readAt, endOfTerm: { state: "cancel" }, reported: false, total: null, windows: [], receivedAt: start - 121_000 }
  const age = Date.parse(stored.readAt) + 48 * 3_600_000 + 1

  for (const report of [undefined, seats.notChecked, expired]) {
    asked.length = 0
    serverNow = start
    for (const view of Object.values(views(components, "aged", report))) assert.match(view, /Cancels at term end/)
    // The page is told when to look again.
    assert.ok(asked.includes(age), "no look at the end of the 48 hours")
    // The server is past it, whatever the browser says.
    serverNow = age
    for (const view of Object.values(views(components, "aged", report))) assert.doesNotMatch(view, /Cancels at term end/)
  }
})
