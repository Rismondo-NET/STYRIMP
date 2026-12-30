import assert from "node:assert/strict"
import fs from "node:fs"
import { createRequire } from "node:module"
import { test } from "node:test"
import vm from "node:vm"
import { createElement } from "react"
import { renderToStaticMarkup } from "react-dom/server"
import ts from "typescript"

const require = createRequire(import.meta.url)

function load(path, modules) {
  const filename = new URL(path, import.meta.url)
  const { outputText } = ts.transpileModule(fs.readFileSync(filename, "utf8"), {
    compilerOptions: { module: ts.ModuleKind.CommonJS, jsx: ts.JsxEmit.ReactJSX },
  })
  const exports = {}
  vm.runInNewContext(outputText, { exports, process: { env: { STYRIMP_VERSION: "9.8.7" } }, require: name => modules[name] ?? require(name) }, { filename: filename.pathname })
  return exports
}

const text = html => html.replace(/<[^>]+>/g, " ").replace(/\s+/g, " ").trim()
const styles = new Proxy({}, { get: (_, name) => String(name) })
const css = { __esModule: true, default: styles }
const stub = { __esModule: true, default: () => null }
const links = require("../lib/navigation.ts")
const overview = require("../lib/partner-overview.ts")

const { Button } = load("../components/ui/button.tsx", { "@/lib/utils": require("../lib/utils.ts") })

const admin = { variant: "admin", roles: ["Partner.Admin"] }
const done = { connected: true, customer: true, synced: true, backup: true, prices: false, signIn: false, approved: false, configured: true }
const everything = buildLinks => ({ ...buildLinks(admin), accessRequests: buildLinks({ ...admin, customerId: null }).accessRequests })

const backupNow = { __esModule: true, default: ({ primary, preview }) => createElement("button", { "data-backup-now": primary ? "primary" : "secondary", "data-preview": preview ? "yes" : "no" }, "Back up now") }
const finishSetup = load("../components/FinishSetup.tsx", { "@/lib/navigation": links, "@/lib/partner-overview": overview, "@/components/BackupNow": backupNow, "./FinishSetup.module.css": css })
const nextSteps = load("../components/NextSteps.tsx", { "@/components/ui/button": { Button }, "./FinishSetup.module.css": css })
const { backupOnce, previewBackupRequest } = require("../lib/backup-now.ts")
const box = ({ children }) => createElement("div", null, children)
const card = { Card: box, CardContent: box, CardDescription: box, CardHeader: box }
const access = load("../components/CustomerAccessView.tsx", { "@/components/Brand": stub, "@/components/SignOutButton": stub, "@/components/ui/card": card })
const missing = load("../components/licenses/MissingMarkup.tsx", {})

test("the optional steps are named once and open only while they can be done", () => {
  const all = overview.optionalSteps(done, everything(links.buildLinks))
  assert.deepEqual(all.map(step => step.id), ["prices", "sign-in", "approve"])
  assert.equal(all[0].action, "Upload price list")
  assert.match(all[0].also.href, /settings\/pricing\?from=overview$/)
  assert.equal(all[2].blocked, "Turn on customer sign-in first.")
  assert.equal(overview.optionalSteps({ ...done, configured: false }, everything(links.buildLinks))[2].blocked, "Set up STYRIMP - Customer Portal first.")
  // A step that waits for another one is listed after it, and an unreadable one is not reported as open.
  assert.deepEqual(overview.nextSteps(done, everything(links.buildLinks)).map(step => step.id), ["prices", "sign-in"])
  assert.deepEqual(overview.nextSteps({ ...done, signIn: true }, everything(links.buildLinks)).map(step => step.id), ["prices", "approve"])
  assert.deepEqual(overview.nextSteps({ ...done, prices: null, signIn: null, approved: null }, everything(links.buildLinks)), [])
  assert.deepEqual(overview.nextSteps({ ...done, prices: true, signIn: true, approved: true }, everything(links.buildLinks)), [])
})

test("setup names the same steps as the Next steps panel and points to the markup", () => {
  const html = renderToStaticMarkup(createElement(finishSetup.default, { setup: { ...done, backup: false }, scope: admin, customers: [], hasCustomers: true }))
  const words = text(html)
  assert.match(words, /Upload a price list/)
  assert.match(words, /Customers see prices after you upload a list and set a markup/)
  assert.match(html, /href="\/msp\/settings\/pricing\?from=overview">Set markup</)
  assert.doesNotMatch(words, /Check prices|Review price lists|Only needed for price estimates/)
})

test("Next steps lists what is open with one action each", () => {
  const steps = overview.nextSteps(done, everything(links.buildLinks))
  const html = renderToStaticMarkup(createElement(nextSteps.default, { steps, userId: "u1" }))
  assert.match(html, /<h2 id="next-steps-title">Next steps<\/h2>/)
  assert.match(html, /Hide next steps/)
  assert.match(html, /href="\/msp\/settings\/price-lists\?from=overview">Upload price list</)
  assert.match(html, /href="\/msp\/settings\/customer-sign-in\?from=overview">Turn on sign-in</)
  assert.equal(renderToStaticMarkup(createElement(nextSteps.default, { steps: [], userId: "u1" })), "")
})

test("a person who waits or is refused is told what to do next", () => {
  const view = (state, account) => text(renderToStaticMarkup(createElement(access.default, { state, account })))
  const waiting = view("pending", { email: "a@example.test", tid: "11111111-2222-3333-4444-555555555555" })
  assert.match(waiting, /approve it and give you a role/)
  assert.match(waiting, /does not email you/)
  assert.match(waiting, /Tell your partner which account and organisation you used/)
  assert.match(waiting, /11111111-2222-3333-4444-555555555555/)
  const refused = view("refused", { email: "a@example.test", tid: "11111111-2222-3333-4444-555555555555" })
  assert.match(refused, /organisation may not be set up for sign-in yet/)
  assert.doesNotMatch(refused, /11111111-2222-3333-4444-555555555555/)
})

test("the missing markup notice names the setting that exists", () => {
  const html = renderToStaticMarkup(createElement(missing.MissingMarkup, { href: "/msp/settings/pricing", customerHref: "/msp/customer?customerId=c#prices" }))
  assert.match(html, /href="\/msp\/settings\/pricing">Set default markup</)
  assert.match(html, /href="\/msp\/customer\?customerId=c#prices">set one for this customer</)
  assert.doesNotMatch(text(renderToStaticMarkup(createElement(missing.MissingMarkup, {}))), /under Billing/)
})

// Synthetic installation state for the whole checklist.
const fresh = { connected: false, customer: false, synced: false, prices: false, backup: false, signIn: false, approved: false, configured: true }
const one = [{ id: "c1", name: "Example Customer", status: "active" }]
const view = (setup, options = {}) => renderToStaticMarkup(createElement(finishSetup.default, { setup, scope: admin, customers: one, hasCustomers: true, ...options }))
const stepsOf = (setup, options = {}) => overview.setupSteps(setup, { links: links.buildLinks(admin), accessRequests: links.buildLinks({ ...admin, customerId: null }).accessRequests,
  target: one[0], customerLink: id => links.buildLinks({ ...admin, customerId: id }).customer, hasCustomers: true, hasActive: true, syncCustomer: one[0], ...options })

test("one checklist runs from Partner Center to the first backup, in that order", () => {
  const steps = stepsOf(fresh)
  assert.deepEqual(steps.map(step => step.id), ["partner-center", "customer", "services", "sync", "sign-in", "approve", "prices", "backup"])
  assert.deepEqual(steps.filter(step => step.required).map(step => step.id), ["partner-center", "customer", "sync", "backup"])
  assert.equal(stepsOf({ ...fresh, missingExpiry: true }).filter(step => step.required).length, 5)
  // A page that comes later in the list never contradicts an earlier one, and the list keeps the words of the Next steps panel.
  const next = overview.optionalSteps(fresh, { ...links.buildLinks(admin), accessRequests: "/msp/customers/access-requests?customerId=all" })
  for (const step of next) assert.equal(steps.find(item => item.id === step.id).label, step.label)
  const html = view(fresh)
  assert.equal((html.match(/id="setup-title"/g) ?? []).length, 1)
  assert.doesNotMatch(html, /Next steps/)
})

test("each step is done, waiting for somebody, next or unknown, only from what the server read", () => {
  const state = (setup, id) => stepsOf(setup).find(step => step.id === id)
  const ready = { ...fresh, connected: true, customer: true }
  assert.equal(state(fresh, "partner-center").state, "next")
  assert.equal(state({ ...fresh, connected: null }, "partner-center").state, "unknown")
  assert.match(state({ ...fresh, connected: null }, "partner-center").note, /^Choose Find customers/)
  assert.equal(state(ready, "customer").state, "done")
  // The sync is queued, waits for Partner Center, failed, or never started because jobs are off.
  const sync = (progress, jobsEnabled = true, synced = false) => state({ ...ready, synced, first: { jobsEnabled, sync: progress && { customerId: "c1", ...progress } } }, "sync")
  const queued = sync({ state: "queued", startedAt: "2026-04-20T18:00:00Z", waitUntil: null })
  assert.deepEqual([queued.state, queued.who], ["waiting", "STYRIMP"])
  const waiting = sync({ state: "waiting", startedAt: "2026-04-20T18:00:00Z", waitUntil: "2026-04-20T18:30:00Z" })
  assert.deepEqual([waiting.state, waiting.who], ["waiting", "Partner Center"])
  assert.match(waiting.note, /wait until 20\.04\.2026, 20:30 Vienna time\. STYRIMP tries again by itself/)
  assert.equal(sync({ state: "failed", startedAt: "2026-04-20T18:00:00Z", waitUntil: null }).state, "next")
  const off = sync({ state: "none", startedAt: null, waitUntil: null }, false)
  assert.equal(off.state, "next")
  assert.match(off.note, /Background jobs are off, so nothing started by itself\. Turn them on in Settings > General/)
  assert.equal(sync({ state: "done", startedAt: "2026-04-20T18:00:00Z", waitUntil: null }, true, true).state, "done")
  assert.equal(sync(null, true, null).state, "unknown")
  // A click never turns a step green: a step is done only when the server says so.
  assert.equal(state({ ...ready, synced: false, first: { sync: { state: "done", customerId: "c1", startedAt: null, waitUntil: null } } }, "sync").state, "next")
})

test("the services step asks for a recorded choice and the approval step names who it waits for", () => {
  const ready = { ...done, backup: false, prices: true }
  const state = (setup, id) => stepsOf(setup).find(step => step.id === id)
  assert.equal(state({ ...ready, first: { modulesChosen: false } }, "services").state, "next")
  assert.match(state({ ...ready, first: { modulesChosen: false } }, "services").note, /starts with Devices only/)
  assert.equal(state({ ...ready, first: { modulesChosen: true } }, "services").state, "done")
  assert.equal(state({ ...ready, first: { modulesChosen: null } }, "services").state, "unknown")
  assert.equal(state({ ...ready }, "services").state, "unknown")
  assert.equal(state({ ...fresh, first: { modulesChosen: false } }, "services").blocked, "Add a customer first.")
  const withSignIn = { ...ready, signIn: true }
  const nobody = state({ ...withSignIn, first: { pendingRequests: 0 } }, "approve")
  assert.deepEqual([nobody.state, nobody.who], ["waiting", "a person at the customer"])
  assert.match(nobody.note, /Nobody has asked yet\. Ask someone at the customer to sign in/)
  const asked = state({ ...withSignIn, first: { pendingRequests: 2 } }, "approve")
  assert.equal(asked.state, "next")
  assert.match(asked.note, /2 people have asked for access/)
  assert.match(state({ ...withSignIn, first: { pendingRequests: 1 } }, "approve").note, /One person has asked/)
  assert.equal(state({ ...withSignIn, first: { pendingRequests: null } }, "approve").state, "next")
  assert.equal(state({ ...ready, signIn: false, first: { pendingRequests: 0 } }, "approve").blocked, "Turn on customer sign-in first.")
  assert.equal(state({ ...withSignIn, approved: true }, "approve").state, "done")
  assert.equal(state({ ...withSignIn, approved: null }, "approve").state, "unknown")
})

test("the panel says what is next, who is waited for and offers the backup button only when it is open", () => {
  const html = view({ ...done, backup: false, first: { jobsEnabled: true, sync: null, backupEnabled: false } })
  assert.match(html, /data-backup-now="primary"/)
  assert.match(text(html), /Daily backups are off, so turn them on in Settings &gt; Backups/)
  assert.match(html, /href="\/msp\/settings\/backups\?from=overview"[^>]*>Open backups</)
  assert.doesNotMatch(view({ ...done, missingExpiry: true }), /data-backup-now/)
  assert.match(view({ ...done, backup: null }), /Could not check/)
  assert.match(text(view({ ...done, backup: null })), /Open Backups to see what the host lists/)
  const waiting = view({ ...fresh, connected: true, customer: true, first: { sync: { state: "queued", customerId: "c1", startedAt: null, waitUntil: null } } })
  assert.match(text(waiting), /Waiting for STYRIMP/)
  assert.match(text(waiting), /Example Customer/)
  assert.match(text(waiting), /changes nothing at Microsoft/)
  // The one filled button belongs to the first required step that is ready for the administrator.
  assert.equal((view(fresh).match(/ui-button-default/g) ?? []).length, 1)
  assert.match(view(fresh), /ui-button-default[^>]*href="\/msp\/customers\?add=1&amp;from=overview"[^>]*>Find customers</)
  assert.equal((waiting.match(/ui-button-default/g) ?? []).length, 0)
  const counts = text(view({ ...done, backup: false }))
  assert.match(counts, /Finish setup \d of 8 done/)
})

test("every link names the exact place, keeps its place in the page and can come back", () => {
  const html = view({ ...done, synced: false, backup: false, prices: null })
  for (const href of html.matchAll(/href="([^"]+)"/g)) assert.match(href[1], /from=overview/)
  assert.match(html, /href="\/msp\/customer\?customerId=c1&amp;from=overview#portal-access"/)
  assert.match(html, /href="\/msp\/customer\?customerId=c1&amp;from=overview#sync"/)
  assert.equal(overview.fromOverview("/msp/customers"), "/msp/customers?from=overview")
  assert.equal(overview.fromOverview("/msp/customer?customerId=c#sync"), "/msp/customer?customerId=c&from=overview#sync")
})

test("suspended customers are never offered a sync or their permissions", () => {
  const suspended = [{ id: "c1", name: "Example Customer", status: "suspended" }]
  const html = view({ ...done, synced: false, first: { modulesChosen: false } }, { customers: suspended })
  const words = text(html)
  assert.match(words, /Every customer is suspended\. Reactivate one on its Customers page\./)
  assert.doesNotMatch(html, /portal-access|#sync/)
  assert.doesNotMatch(words, /Open sync|Review permissions/)
  // The way out is the customer list, where a customer is reactivated.
  assert.match(html, /href="\/msp\/customers\?from=overview">Open customers</)
  assert.doesNotMatch(html, /Open notifications/)
})

test("with background jobs off the sync step says where to turn them on", () => {
  const html = view({ ...done, synced: false, first: { jobsEnabled: false, sync: { state: "none", startedAt: null, waitUntil: null } } })
  assert.match(html, /href="\/msp\/settings\/general\?from=overview">Open general settings</)
  assert.match(html, /ui-button-default[^>]*href="\/msp\/customer\?customerId=c1&amp;from=overview#sync"[^>]*>Open sync</)
})

test("setup and the Next steps panel appear only for an exact partner administrator", () => {
  for (const roles of [["Partner.DeviceOperator"], ["Customer.Admin"], ["partner.admin"], []])
    assert.equal(renderToStaticMarkup(createElement(finishSetup.default, { setup: fresh, scope: { variant: "admin", roles }, customers: one })), "")
  assert.equal(renderToStaticMarkup(createElement(finishSetup.default, { setup: fresh, scope: { variant: "customer", roles: ["Partner.Admin"] }, customers: one })), "")
  assert.match(text(renderToStaticMarkup(createElement(finishSetup.default, { setup: null, scope: admin, customers: one }))), /Could not check setup\. Reload Overview/)
})

test("an installation that finished setup keeps its panel closed, and the same next steps hide the same way", () => {
  // Detail from a newer API changes nothing about closing, and an older API's answer works as before.
  const closed = { ...done, first: { jobsEnabled: false, modulesChosen: false, pendingRequests: 0, sync: { state: "none", startedAt: null, waitUntil: null }, backupEnabled: false } }
  assert.equal(overview.needsSetup(closed), false)
  assert.equal(overview.needsSetup(done), false)
  assert.equal(view(closed), "")
  const ids = setup => overview.nextSteps(setup, everything(links.buildLinks)).map(step => step.id)
  assert.deepEqual(ids(done), ids(closed))
  assert.deepEqual(ids({ ...closed, signIn: true, first: { pendingRequests: 0 } }), ["prices", "approve"])
  assert.equal(overview.optionalSteps({ ...closed, signIn: true, first: { pendingRequests: 0 } }, everything(links.buildLinks))[2].state, "waiting")
  const html = renderToStaticMarkup(createElement(nextSteps.default, { steps: overview.nextSteps({ ...closed, signIn: true, first: { pendingRequests: 0 } }, everything(links.buildLinks)), userId: "u1" }))
  assert.match(text(html), /Waiting for a person at the customer/)
})

test("the customer page tells the truth about the first sync of the customer that was just added", () => {
  const sync = (state, extra = {}) => ({ ...done, synced: false, first: { jobsEnabled: true, sync: { state, customerId: "c1", startedAt: "2026-04-20T18:00:00Z", waitUntil: null, ...extra } } })
  assert.match(overview.addedNotice(sync("queued"), "c1"), /STYRIMP queued the first read of devices\. It reads only/)
  assert.match(overview.addedNotice(sync("waiting", { waitUntil: "2026-04-20T18:30:00Z" }), "c1"), /Partner Center asked STYRIMP to wait until 20\.04\.2026, 20:30 Vienna time/)
  assert.match(overview.addedNotice(sync("failed"), "c1"), /did not finish/)
  assert.match(overview.addedNotice(sync("done"), "c1"), /finished/)
  // Another customer was added later: the first read belongs to the first one.
  assert.doesNotMatch(overview.addedNotice(sync("queued"), "c2"), /queued/)
  assert.match(overview.addedNotice(sync("queued"), "c2"), /hourly sync also reads this customer/)
  assert.match(overview.addedNotice({ ...sync("none"), first: { jobsEnabled: false, sync: { state: "none", startedAt: null, waitUntil: null } } }, "c1"), /Background jobs are off, so nothing was synced/)
  for (const unknown of [null, undefined, { ...done }, { ...done, first: { sync: null } }])
    assert.match(overview.addedNotice(unknown, "c1"), /Could not check whether the first sync started/)
  assert.match(overview.addedNotice(sync("queued"), "c1"), /^Adding a customer gives nobody portal access\./)
})

function answers(script) {
  const calls = []
  return { calls, request: async (url, init = {}) => {
    calls.push({ url, method: init.method ?? "GET", body: init.body && JSON.parse(init.body) })
    const answer = script.shift()
    if (answer instanceof Error) throw answer
    return Response.json(answer.body, { status: answer.status ?? 200 })
  } }
}

test("Back up now uses the existing settings, waits for the host's answer and trusts nothing else", async () => {
  const status = (extra = {}) => ({ body: { revision: "r1", pending: false, lowSpace: false, lastResult: null, ...extra } })
  const run = async script => {
    const { calls, request } = answers(script)
    const reports = []
    const result = await backupOnce(request, new AbortController().signal, report => reports.push(report), { poll: 1, limit: 200 })
    return { calls, reports, result }
  }
  let { calls, reports, result } = await run([status(), { status: 202, body: { requestId: "q1" } }, status({ lastResult: null }), status({ lastResult: { requestId: "other", state: "failed" } }), status({ lastResult: { requestId: "q1", state: "verified" } })])
  assert.equal(result, true)
  assert.deepEqual(calls[1], { url: "/api/v1/admin/backups", method: "POST", body: { revision: "r1", values: null } })
  assert.equal(reports.at(-1).text, "Backup verified.")
  assert.equal(reports.at(-1).tone, "status")
  ;({ reports, result } = await run([status(), { status: 202, body: { requestId: "q1" } }, status({ lastResult: { requestId: "q1", state: "failed" } })]))
  assert.deepEqual([result, reports.at(-1).tone], [false, "alert"])
  assert.match(reports.at(-1).text, /backup failed/)
  ;({ calls, reports, result } = await run([status({ pending: true })]))
  assert.deepEqual([result, calls.length], [false, 1])
  assert.match(reports.at(-1).text, /already running/)
  ;({ calls, reports, result } = await run([status({ lowSpace: true })]))
  assert.deepEqual([result, calls.length], [false, 1])
  assert.match(reports.at(-1).text, /too little disk space/)
  ;({ reports, result } = await run([status(), { status: 409, body: { message: "Backup settings changed. Reload the page and review them." } }]))
  assert.deepEqual([result, reports.at(-1).text], [false, "Backup settings changed. Reload the page and review them."])
  ;({ reports, result } = await run([new Error("offline")]))
  assert.deepEqual([result, reports.at(-1).tone], [false, "alert"])
  assert.match(reports.at(-1).text, /Could not reach the backup service on the host/)
  ;({ reports, result } = await run([status(), { status: 202, body: { requestId: "q1" } }, ...Array.from({ length: 400 }, () => status())]))
  assert.equal(result, false)
  assert.match(reports.at(-1).text, /did not confirm the backup/)
})

test("several active customers are never called suspended, even when the list of customers is empty", () => {
  const html = (customers, activeCount) => renderToStaticMarkup(createElement(finishSetup.default, { setup: { ...done, synced: false }, scope: admin, customers, hasCustomers: true, activeCount }))
  // Overview of all customers gets the count from the server and may hold no list at all.
  for (const list of [[], one, [...one, { id: "c2", name: "Other", status: "suspended" }]]) {
    const view = html(list, 3)
    assert.doesNotMatch(text(view), /suspended/)
    assert.match(view, /Open sync|Choose customer/)
  }
  assert.match(text(html([], 0)), /Every customer is suspended/)
  assert.match(text(html([{ id: "c1", name: "Example Customer", status: "suspended" }], undefined)), /Every customer is suspended/)
  assert.doesNotMatch(text(html(one, undefined)), /suspended/)
})

test("a read that cannot happen or has no result is not shown as queued, and says what to do", () => {
  const ready = { ...fresh, connected: true, customer: true }
  const sync = progress => stepsOf({ ...ready, first: { jobsEnabled: progress.reason !== "jobs-off", sync: { customerId: "c1", startedAt: "2026-04-20T18:00:00Z", waitUntil: null, ...progress } } }).find(step => step.id === "sync")
  const off = sync({ state: "stalled", reason: "jobs-off" })
  assert.deepEqual([off.state, off.also.label], ["next", "Open general settings"])
  assert.match(off.note, /Background jobs are off, so the queued read waits/)
  assert.match(sync({ state: "stalled", reason: "nothing-on" }).note, /No sync is on for this customer now/)
  assert.match(sync({ state: "stalled", reason: "late" }).note, /No result 30 minutes after/)
  assert.match(sync({ state: "failed", reason: "not-queued" }).note, /could not be queued completely\. The hourly sync reads this customer by itself, or open the customer and choose Sync now/)
  assert.match(sync({ state: "stalled", reason: "unconfirmed" }).note, /could not confirm that the first read was queued\. The hourly sync reads this customer by itself/)
  for (const progress of [{ state: "stalled", reason: "late" }, { state: "failed", reason: "not-queued" }, { state: "stalled", reason: "unconfirmed" }]) assert.equal(sync(progress).who, undefined)
  const notice = progress => overview.addedNotice({ ...done, synced: false, first: { jobsEnabled: true, sync: { customerId: "c1", startedAt: null, waitUntil: null, ...progress } } }, "c1")
  assert.match(notice({ state: "stalled", reason: "jobs-off" }), /Background jobs are off, so the queued read waits/)
  assert.match(notice({ state: "stalled", reason: "nothing-on" }), /No sync is on/)
  assert.match(notice({ state: "stalled", reason: "late" }), /No result 30 minutes after/)
  assert.match(notice({ state: "failed", reason: "not-queued" }), /could not be queued completely\. The hourly sync reads this customer by itself/)
  assert.match(notice({ state: "stalled", reason: "unconfirmed" }), /could not confirm that the first read was queued\. The hourly sync reads this customer by itself/)
  for (const progress of [{ state: "stalled", reason: "late" }, { state: "failed", reason: "not-queued" }, { state: "stalled", reason: "unconfirmed" }]) assert.doesNotMatch(notice(progress), /queued the first read/)
})

// The first read belongs to one customer. The checklist shows its state with that customer's name and link, and never with another one.
const two = [...one, { id: "c2", name: "Second Customer", status: "active" }]
const read = (state, extra = {}) => ({ ...fresh, connected: true, customer: true, first: { jobsEnabled: true, sync: { state, customerId: "c1", customerName: "Example Customer", startedAt: "2026-04-20T18:00:00Z", waitUntil: null, ...extra } } })
const syncRow = html => /<li class="step">(?:(?!<\/li>).)*Sync permitted services.*?<\/li>/s.exec(html)[0]

test("the first read is shown only with its own customer, even when another one is selected", () => {
  const html = view(read("queued"), { scope: { ...admin, customerId: "c2" }, customers: two })
  const row = syncRow(html)
  assert.match(text(row), /Waiting for STYRIMP/)
  assert.match(text(row), /Example Customer/)
  assert.doesNotMatch(text(row), /Second Customer/)
  assert.match(row, /href="\/msp\/customer\?customerId=c1[^"]*#sync/)
  assert.doesNotMatch(row, /customerId=c2/)
  // Its name comes from the answer when the page lists only the selected customer.
  const only = syncRow(view(read("queued"), { scope: { ...admin, customerId: "c2" }, customers: [two[1]], hasCustomers: true, activeCount: 2 }))
  assert.match(text(only), /Waiting for STYRIMP/)
  assert.match(text(only), /Example Customer/)
  assert.match(only, /customerId=c1/)
})

test("a first read of a customer that cannot be resolved is not combined with the selected one", () => {
  const unknown = read("queued", { customerId: "gone", customerName: null })
  for (const options of [{ customers: two, scope: { ...admin, customerId: "c2" } }, { customers: one }]) {
    const row = syncRow(view(unknown, options))
    assert.doesNotMatch(text(row), /Waiting for STYRIMP|queued on the background job server/)
    assert.doesNotMatch(row, /customerId=gone/)
  }
  const steps = stepsOf(unknown, { syncCustomer: undefined, target: two[1] })
  assert.equal(steps.find(step => step.id === "sync").state, "next")
  assert.doesNotMatch(steps.find(step => step.id === "sync").note, /queued|failed|finished/)
  // The same holds for a failure: it is never attributed to the selected customer.
  const failed = stepsOf(read("failed", { customerId: "gone", customerName: null }), { syncCustomer: undefined, target: two[1] }).find(step => step.id === "sync")
  assert.doesNotMatch(failed.note, /did not finish|could not be queued/)
})

test("selecting a suspended customer never says that every customer is suspended unless it is true", () => {
  const suspended = [{ id: "c3", name: "Paused Customer", status: "suspended" }]
  const page = (activeCustomers, complete = false) => text(view({ ...fresh, connected: true, customer: true, first: { jobsEnabled: true, activeCustomers } },
    { customers: suspended, scope: { ...admin, customerId: "c3" }, complete }))
  // Another customer is active: the page lists only the selected one, the server counted the rest.
  assert.doesNotMatch(page(2), /suspended/)
  // Nothing is known about the others: nothing is claimed.
  assert.doesNotMatch(page(undefined), /suspended/)
  assert.doesNotMatch(page(null), /suspended/)
  // Truly none is active.
  assert.match(page(0), /Every customer is suspended/)
})

test("a preview never sends a backup request", async () => {
  const html = renderToStaticMarkup(createElement(finishSetup.default, { setup: { ...done, backup: false }, scope: { ...admin, preview: true }, customers: one, hasCustomers: true }))
  assert.match(html, /data-preview="yes"/)
  assert.doesNotMatch(renderToStaticMarkup(createElement(finishSetup.default, { setup: { ...done, backup: false }, scope: admin, customers: one, hasCustomers: true })), /data-preview="yes"/)
  const real = globalThis.fetch
  let sent = 0
  globalThis.fetch = async () => { sent++; throw new Error("A preview must not send requests.") }
  try {
    const reports = []
    const result = await backupOnce(previewBackupRequest(), new AbortController().signal, report => reports.push(report), { poll: 1, limit: 1000 })
    assert.equal(result, true)
    assert.equal(sent, 0)
    assert.equal(reports.at(-1).text, "Backup verified.")
  } finally { globalThis.fetch = real }
  // The real component wires the stub in, and the page it sits on has no request of its own.
  const source = fs.readFileSync(new URL("../components/BackupNow.tsx", import.meta.url), "utf8")
  assert.match(source, /preview \? previewBackupRequest\(\) : request/)
  assert.match(source, /if \(verified && !preview\) router\.refresh\(\)/)
})
