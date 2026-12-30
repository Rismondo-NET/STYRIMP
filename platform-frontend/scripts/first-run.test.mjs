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

const finishSetup = load("../components/FinishSetup.tsx", { "@/lib/navigation": links, "@/lib/partner-overview": overview, "./FinishSetup.module.css": css })
const nextSteps = load("../components/NextSteps.tsx", { "@/components/ui/button": { Button }, "./FinishSetup.module.css": css })
const box = ({ children }) => createElement("div", null, children)
const card = { Card: box, CardContent: box, CardDescription: box, CardHeader: box }
const access = load("../components/CustomerAccessView.tsx", { "@/components/Brand": stub, "@/components/SignOutButton": stub, "@/components/ui/card": card })
const missing = load("../components/licenses/MissingMarkup.tsx", {})

test("the optional steps are named once and open only while they can be done", () => {
  const all = overview.optionalSteps(done, everything(links.buildLinks))
  assert.deepEqual(all.map(step => step.id), ["prices", "sign-in", "approve"])
  assert.equal(all[0].action, "Upload price list")
  assert.match(all[0].also.href, /settings\/pricing$/)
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
  assert.match(html, /href="\/msp\/settings\/pricing">Set markup</)
  assert.doesNotMatch(words, /Check prices|Review price lists|Only needed for price estimates/)
})

test("Next steps lists what is open with one action each", () => {
  const steps = overview.nextSteps(done, everything(links.buildLinks))
  const html = renderToStaticMarkup(createElement(nextSteps.default, { steps, userId: "u1" }))
  assert.match(html, /<h2 id="next-steps-title">Next steps<\/h2>/)
  assert.match(html, /Hide next steps/)
  assert.match(html, /href="\/msp\/settings\/price-lists">Upload price list</)
  assert.match(html, /href="\/msp\/settings\/customer-sign-in">Turn on sign-in</)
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
