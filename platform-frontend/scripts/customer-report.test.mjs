import assert from "node:assert/strict"
import { readFileSync } from "node:fs"
import { createRequire } from "node:module"
import test from "node:test"
import vm from "node:vm"
import { createElement } from "react"
import { renderToStaticMarkup } from "react-dom/server"
import ts from "typescript"
import * as navigation from "../lib/navigation.ts"
import * as datetime from "../lib/datetime.ts"
import * as billing from "../lib/billing.ts"

const require = createRequire(import.meta.url)
function load(path, modules, globals = {}) {
  const filename = new URL(path, import.meta.url)
  const { outputText } = ts.transpileModule(readFileSync(filename, "utf8"), {
    compilerOptions: { module: ts.ModuleKind.CommonJS, jsx: ts.JsxEmit.ReactJSX },
  })
  const exports = {}
  vm.runInNewContext(outputText, { ...globals, exports, require: name => modules[name] ?? require(name) }, { filename: filename.pathname })
  return exports
}

const imports = {
  "@/components/ui/button": load("../components/ui/button.tsx", { "@/lib/utils": require("../lib/utils.ts") }),
  "@/lib/datetime": datetime, "@/lib/billing": billing,
  "./CustomerReport.module.css": { __esModule: true, default: {} },
}
const components = load("../components/CustomerReport.tsx", imports)
const asOf = "2024-03-31T22:01:00Z"
const example = {
  customer: "Example", month: "2024-03", asOf, seats: null, requests: null, devices: null, azure: null, licenses: null,
}
const handout = data => renderToStaticMarkup(createElement(components.Handout, { report: { ...example, ...data } }))

test("the handout keeps prices per cycle and currency and renders only customer fields", () => {
  const item = { name: "Example product", cycle: "Monthly", quantity: 3, renewal: "2024-05-01", currency: "EUR", sellingPrice: 42,
    partnerCost: "private", margin: "private", markupPercent: "private", providerError: "private" }
  const licenses = { readAt: asOf, showPrices: true, listMonth: "2024-04-01", items: [item, { ...item, cycle: "Annual", sellingPrice: 500 }] }
  const html = handout({ licenses, tags: ["private"], requests: [{ createdAt: asOf, kind: "Change seats", outcome: "Completed", staff: "private", note: "private" }],
    azure: { readAt: asOf, dataThrough: "2024-03-31", amount: 35, currency: "GBP" } })
  for (const text of ["01.04.2024", "01.05.2024", "March 2024", "42,00 EUR", "500,00 EUR", "35,00 GBP", "Monthly", "Annual", "Completed"])
    assert.ok(html.includes(text), text)
  assert.doesNotMatch(html, /private|542,00|577,00/)
  assert.doesNotMatch(handout({ licenses: { ...licenses, showPrices: false } }), /EUR|Price|selling prices|GBP/)
})

test("missing readings, unknown quantities, actual zero and a failed read are distinct", () => {
  const html = handout({ seats: { beforeAt: null, readAt: asOf, items: [{ name: "Product", before: null, after: 4, change: null }] },
    devices: { readAt: null, count: null, changes: [] }, requests: [], azure: { readAt: null, amount: null } })
  assert.match(html, /Changes are unknown/)
  assert.match(html, /Device count unavailable/)
  assert.match(html, /No saved requests/)
  assert.match(html, /No billed usage available/)
  assert.doesNotMatch(html, />0</)
  assert.match(handout({ devices: { readAt: asOf, count: 0, changes: [] } }), /latest read · 0/)
  const preview = report => renderToStaticMarkup(createElement(components.CustomerReport,
    { report, months: ["2024-03"], selected: "2024-03", back: "/msp/customer", customerId: "customer" }))
  assert.match(preview(null), /role="alert"/)
  assert.match(preview(null), /disabled=""/)
  assert.doesNotMatch(preview({ ...example, month: "2024-02" }), /<article/)
  assert.match(preview(example), /<article/)
})

test("the standalone page checks the exact role before loading one explicitly selected customer", async () => {
  const customerId = "11111111-1111-4111-8111-111111111111"
  const calls = []
  let role
  const page = load("../app/(admin)/msp/customer/report/page.tsx", {
    "@/components/CustomerReport": components, "@/lib/navigation": navigation, "@/lib/datetime": datetime,
    "@/lib/page-session": { requirePageSession: async () => ({ user: { roles: [role] } }) },
    "next/navigation": { redirect: () => { throw new Error("redirect") } },
    "@/lib/overview-loader": { loadOptionalJson: async path => { calls.push(path); return { data: null } } },
  }).default
  for (role of ["Customer.Admin", "Partner.DeviceOperator", "partner.admin"])
    await assert.rejects(page({ searchParams: { customerId } }), /redirect/)
  role = "Partner.Admin"
  await assert.rejects(page({ searchParams: { customerId: [customerId, customerId] } }), /redirect/)
  await page({ searchParams: { customerId, month: "9999-12" } })
  assert.deepEqual(calls, [])
  const result = await page({ searchParams: { customerId } })
  assert.deepEqual(calls, [`/api/v1/admin/customers/${customerId}/service-report?month=${result.props.selected}`])
  assert.equal(result.props.months.length, 24)
  assert.equal(result.props.back, `/msp/customer?customerId=${customerId}`)
  assert.equal(navigation.buildConsoleLinks({ variant: "admin", roles: [role], customerId }).customerReport,
    `/msp/customer/report?customerId=${customerId}`)
})

test("the current Vienna month and prior month use actual names and flag unreadable history locally", () => {
  const html = handout({ month: "2024-04",
    seats: { beforeAt: null, beforeUnreadable: true, readAt: asOf, items: [{ name: "Product", before: null, after: 3, change: null }] },
    requests: [{ createdAt: asOf, kind: "Change seats", product: "Plan A", quantity: 20, renewalDate: "2024-05-01", outcome: "Scheduled" },
      { createdAt: asOf, kind: "Change seats", product: "Plan B", seatDelta: -3, completedAt: asOf, outcome: "Completed" }],
    devices: { readAt: null, count: null, incomplete: true, changes: [] } })
  for (const text of ["Month to date, until 01.04.2024", "March 2024", "April 2024", "seat history could not be read",
    "Requests opened in earlier months are not listed", "Plan A", "20", "At renewal 01.05.2024", "Scheduled", "Plan B", "-3",
    "Completed 01.04.2024", "device results could not be confirmed"])
    assert.ok(html.includes(text), text)
  assert.doesNotMatch(html, /Selected|Previous|No device results|No successful device/)
  assert.doesNotMatch(handout({}), /Month to date/)
  assert.match(handout({ month: "2024-01", seats: { beforeAt: null, readAt: null, unreadable: true, items: [] } }), /December 2023/)
})

test("renewal states, data warnings and estimated totals stay explicit in the handout", () => {
  const item = { name: "Plan", cycle: "Annual", quantity: 33, renewal: null, currency: "GBP", sellingPrice: 3 }
  const lines = [
    { ...item, autoRenew: false, termEnd: "2027-01-15" },
    { ...item, autoRenew: true, termEnd: "2024-03-30" },
    { ...item, autoRenew: null, termEnd: "2024-06-30" },
    { ...item, noEndDate: true },
  ]
  const html = handout({ licenses: { readAt: asOf, showPrices: true, stale: true, items: lines },
    devices: { readAt: asOf, count: 15, syncFailed: true, changes: [{ kind: "Devices registered", count: 49 }] },
    azure: { readAt: asOf, dataThrough: "2024-03-31", amount: 35, currency: "GBP", stale: true } })
  for (const text of ["Ends 15.01.2027, auto-renew off", "Term date passed 30.03.2024", "auto-renew unknown", "No end date",
    "Estimated total", "Total per billing cycle", "Devices registered", "inventory update failed", "inventory may be out of date",
    "The last successful snapshot is shown.", "Excludes reservations and savings plans."])
    assert.ok(html.includes(text), text)
  assert.equal(html.split("This report is not an invoice.").length, 2)
  assert.doesNotMatch(html, /selling price|Renews 30.03.2024|Check the last reading/)
})

test("sender is text only, scoped to this sign-in and absent from form submissions", () => {
  const props = { months: ["2024-03"], selected: "2024-03", back: "/msp/customer", customerId: "customer", report: example }
  const html = renderToStaticMarkup(createElement(components.CustomerReport, props))
  const input = html.match(/<input type="text"[^>]+>/)?.[0]
  assert.match(input, /maxLength="200"/i)
  assert.doesNotMatch(input, /name=/i)
  const sheet = renderToStaticMarkup(createElement(components.Handout, { report: example, sender: "<Example>" }))
  assert.match(sheet, /Prepared by &lt;Example&gt;/)
  assert.doesNotMatch(sheet, /<Example>/)
  const react = { ...require("react"), useSyncExternalStore: (_, read) => read() }
  const values = new Map()
  const window = { sessionStorage: { getItem: key => values.get(key), setItem: (key, value) => values.set(key, value) } }
  const { CustomerReport } = load("../components/CustomerReport.tsx", { ...imports, react }, { window })
  values.set("styrimp:report-sender:session:customer", "Example team")
  assert.doesNotMatch(renderToStaticMarkup(createElement(CustomerReport, props)), /Example team/)
  const preview = renderToStaticMarkup(createElement(CustomerReport, { ...props, signedInAt: "session" }))
  assert.match(preview, /Prepared by Example team/)
})

test("uncertain device actions show only confirmed counts and the uncertainty stays with the action", () => {
  const html = handout({ devices: { readAt: asOf, count: 15, incomplete: true, changes: [
    { kind: "Devices registered", count: 0, incomplete: true },
    { kind: "Devices moved", count: 2, incomplete: true },
    { kind: "Devices removed", count: 3, incomplete: false },
  ] } })
  assert.match(html, /Some device results could not be confirmed\./)
  assert.match(html, /Devices registered.*Unknown/)
  assert.doesNotMatch(html, />0</)
  assert.match(html, /2 confirmed, some not confirmed/)
  assert.match(html, />3</)
  assert.doesNotMatch(html, /3 confirmed/)
})
