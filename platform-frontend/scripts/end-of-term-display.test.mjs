import assert from "node:assert/strict"
import fs from "node:fs"
import { createRequire } from "node:module"
import test from "node:test"
import ts from "typescript"
import * as datetime from "../lib/datetime.ts"
import { liveAttention, storedAttention, windowChanges } from "../lib/overview-attention.ts"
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
const read = "2027-01-10T08:00:00Z"
const stored = { state: "cancel", readAt: read, attemptedAt: read, expiresAt: "2027-01-12T08:00:00Z" }
/** One end-of-term answer as the server sends it: a value with its expiry, or a failed attempt. */
const answer = (state, attemptedAt, extra = {}) => ({ state, attemptedAt,
  ...(state === "unknown" ? {} : { expiresAt: new Date(Date.parse(attemptedAt) + 48 * 3_600_000).toISOString() }), ...extra })
const seatsBody = (id, endOfTerm, readAt = new Date(Date.now()).toISOString()) =>
  ({ subscriptionId: id, readAt, endOfTerm, reported: false, total: null, windows: [] })
const now = () => new Date(Date.now()).toISOString()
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
    const report = await live(t, id, status, { message: "No.", attemptedAt: now() })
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
    const newer = answer("renew", new Date(Date.now() + 1000).toISOString())
    assert.match(views(inventory(), id, undefined, { stored: newer }).list, /Renews/)
    t.mock.timers.tick(60_000)
    await live(t, id, 200, seatsBody(id, answer("extended", now())))
    assert.match(views(inventory(), id, undefined).list, /Extended service term/)
  })
}

test("a live read before the last sync does not speak for the term after it", async t => {
  const id = "synced"
  t.mock.timers.enable({ apis: ["Date"], now: start })
  await live(t, id, 200, seatsBody(id, answer("renew", now())))
  assert.match(views(inventory(), id, undefined).list, /Renews/)
  const after = { syncedAt: new Date(start + 60_000).toISOString(), stored: answer("unknown", read, { readAt: read }) }
  assert.doesNotMatch(views(inventory(), id, undefined, after).list, /Renews/)
})

test("the newest attempt decides, also while the seats of a cached answer keep their old time", async t => {
  const id = "cached"
  t.mock.timers.enable({ apis: ["Date"], now: start })
  // The list was read before the check that failed; the cached seats are from the same moment as the listed value.
  await live(t, id, 200, seatsBody(id, answer("unknown", "2027-01-10T10:00:00Z", { failedAt: "2027-01-10T10:00:00Z" }), read))
  const cached = seats.receivedSeats(seatsBody(id, seats.seenTerm(`${base}/${id}/reducible-seats`), read), null, Date.now())
  for (const view of Object.values(views(inventory(), id, cached))) assert.match(view, /Unknown[\s\S]*Could not be read 10\.01\.2027, 11:00/)

  // A later successful read, still with the old seats.
  await live(t, id, 200, seatsBody(id, answer("renew", "2027-01-10T11:00:00Z"), read))
  for (const view of Object.values(views(inventory(), id, undefined))) assert.match(view, /Renews/)
})

test("on a tie Unknown beats a known instruction, from either side", async t => {
  t.mock.timers.enable({ apis: ["Date"], now: start })
  await live(t, "tie-live", 200, seatsBody("tie-live", answer("unknown", read), read))
  for (const view of Object.values(views(inventory(), "tie-live", undefined))) assert.doesNotMatch(view, /Cancels at term end/)
  await live(t, "tie-list", 200, seatsBody("tie-list", answer("cancel", read), read))
  const listed = { stored: answer("unknown", read, { readAt: read }) }
  for (const view of Object.values(views(inventory(), "tie-list", undefined, listed))) assert.doesNotMatch(view, /Cancels at term end/)
})

test("a value ends at the instant the server gave, without a live read, after a skipped one and after an expired one", t => {
  t.mock.timers.enable({ apis: ["Date"], now: start })
  let serverNow = start
  const asked = []
  const components = inventory({ "@/lib/server-clock": { ...serverClock, useServerNow: (readAt, instants) => { asked.push(...instants); return serverNow } } })
  // The last day of the term is over at midnight in Vienna, long before the value is 48 hours old.
  const over = "2027-01-10T23:00:00Z"
  const ending = { stored: { ...stored, expiresAt: over } }
  const expired = { readAt: read, endOfTerm: ending.stored, reported: false, total: null, windows: [], receivedAt: start - 121_000 }

  for (const report of [undefined, seats.notChecked, expired]) {
    asked.length = 0
    serverNow = start
    for (const view of Object.values(views(components, "ending", report, ending))) assert.match(view, /Cancels at term end/)
    // The page is told when to look again.
    assert.ok(asked.includes(Date.parse(over)), "no look at the end of the value")
    // The server is past it, whatever the browser says.
    serverNow = Date.parse(over)
    for (const view of Object.values(views(components, "ending", report, ending))) assert.doesNotMatch(view, /Cancels at term end/)
  }
})

test("the alert follows what the page read, and ends at the same instant", async t => {
  const id = "alerted", key = "m:2027-01-25"
  t.mock.timers.enable({ apis: ["Date"], now: start })
  const items = storedAttention({ readAt: now(), customers: [{ id: "a", name: "Test", status: "active", devices: null, licenses: {
    licensesSyncEnabled: true, licensesLastSyncSuccessAt: now(), licensesLastSyncStatus: "success", suspended: 0, suspendedIds: [],
    hasSubscriptions: true, waiting: 0, toOrder: 0, endingKeys: [key], renewingKeys: [],
    termEnds: [{ ...stored, termDay: "2027-01-25", key, subscriptionId: id }] } }] }, { variant: "admin", roles: ["Partner.Admin"] }).items
  const alert = () => liveAttention(items, Date.now()).find(item => item.id.split(":")[1] === "ending").text
  assert.match(alert(), /End of term: Cancels at term end\./)
  assert.ok(windowChanges(items).includes(Date.parse(stored.expiresAt)), "no look at the end of the value")

  await live(t, id, 409, { message: "No.", attemptedAt: now() })
  assert.match(alert(), /Check what happens at term end\. End of term: Unknown\.$/)

  t.mock.timers.tick(60_000)
  await live(t, id, 200, seatsBody(id, answer("renew", now(), { termDay: "2027-01-25" })))
  assert.match(alert(), /End of term: Renews\./)
})

/** The alert of one subscription whose term ends on 15.01.2027, with the cancellation that was stored for it. */
function alertFor(id) {
  const items = storedAttention({ readAt: now(), customers: [{ id: "a", name: "Test", status: "active", devices: null, licenses: {
    licensesSyncEnabled: true, licensesLastSyncSuccessAt: read, licensesLastSyncStatus: "success", suspended: 0, suspendedIds: [],
    hasSubscriptions: true, waiting: 0, toOrder: 0, endingKeys: ["m:2027-01-15"], renewingKeys: [],
    termEnds: [{ ...stored, termDay: "2027-01-15", key: "m:2027-01-15", subscriptionId: id }] } }] },
    { variant: "admin", roles: ["Partner.Admin"] }).items
  return () => liveAttention(items, Date.now()).find(item => item.id.split(":")[1] === "ending").text
}
const january = { termEnd: "2027-01-15T00:00:00Z", stored: { ...stored, termDay: "2027-01-15" } }

test("an answer for a term that replaced the shown one is Unknown beside it, until the inventory refreshes", async t => {
  const id = "replaced"
  t.mock.timers.enable({ apis: ["Date"], now: start })
  const alert = alertFor(id)
  await live(t, id, 200, seatsBody(id, answer("renew", now(), { termDay: "2028-01-15" })))
  for (const view of Object.values(views(inventory(), id, undefined, january))) {
    assert.match(view, /Unknown/)
    assert.doesNotMatch(view, /Renews|Cancels at term end/)
  }
  assert.match(alert(), /End of term: Unknown\.$/)

  // The page read its inventory again and shows the new term.
  const refreshed = { termEnd: "2028-01-15T00:00:00Z", syncedAt: read, stored: answer("unknown", read, { readAt: read, termDay: "2028-01-15" }) }
  for (const view of Object.values(views(inventory(), id, undefined, refreshed))) assert.match(view, /Renews/)
})

test("an answer without a term day never takes the place of what a row with a day shows", async t => {
  const id = "dayless"
  t.mock.timers.enable({ apis: ["Date"], now: start })
  const alert = alertFor(id)
  const report = await live(t, id, 200, seatsBody(id, answer("renew", now())))
  for (const view of Object.values(views(inventory(), id, report, january))) assert.match(view, /Cancels at term end/)
  assert.match(alert(), /End of term: Cancels at term end\./)
  // A row that names no term can show it.
  assert.match(views(inventory(), id, report, { stored: undefined }).drawer, /Renews/)

  // A failed read names no day either, and still takes the claim away.
  t.mock.timers.tick(60_000)
  await live(t, id, 409, { message: "No.", attemptedAt: now() })
  for (const view of Object.values(views(inventory(), id, undefined, january))) assert.doesNotMatch(view, /Cancels at term end|Renews/)
  assert.match(alert(), /End of term: Unknown\.$/)
})
