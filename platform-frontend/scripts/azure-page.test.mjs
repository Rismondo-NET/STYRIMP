import { rowSubjects, statusCategories } from "../lib/inventory-table.ts"
import { syncDemo } from "../components/preview/azure-costs.ts"
import * as azureSync from "../lib/azure-sync.ts"
import * as billing from "../lib/billing.ts"
import * as requestPrices from "../lib/request-prices.ts"
import * as assignedSeats from "../lib/assigned-seats.ts"
import * as source from "../lib/source.ts"
import * as navigation from "../lib/navigation.ts"
import * as roles from "../lib/roles.ts"
import assert from "node:assert/strict"
import fs from "node:fs"
import { createRequire } from "node:module"
import test from "node:test"
import vm from "node:vm"
import { createElement } from "react"
import { renderToReadableStream } from "react-dom/server"
import ts from "typescript"
import { formatDateTime } from "../lib/datetime.ts"
import { awaitsApproval, isApprovedRequest } from "../lib/dashboard-data.ts"
import * as renewals from "../lib/renewal-requests.ts"
import { cn } from "../lib/utils.ts"
import { retryWindow } from "../lib/retry-wait.ts"

const require = createRequire(import.meta.url)
function component(path, modules) {
  const filename = new URL(`../components/${path}.tsx`, import.meta.url)
  const { outputText } = ts.transpileModule(fs.readFileSync(filename, "utf8"), {
    compilerOptions: { module: ts.ModuleKind.CommonJS, jsx: ts.JsxEmit.ReactJSX },
  })
  const exports = {}
  vm.runInNewContext(outputText, { exports, process: { env: {} }, URLSearchParams, fetch: () => { throw new Error("Unexpected browser request") }, require: name => modules[name] ?? require(name) }, { filename: filename.pathname })
  return exports
}

const accessHint = component("ModuleAccessHint", { "@/lib/roles": roles, "@/lib/navigation": navigation })
const ui = { "@/lib/utils": { cn } }
const requestDialog = { __esModule: true, default: () => null }
// Draws every row with its columns, and the details of the opened row. The real table needs a browser, see check-inventory.mjs.
const inventoryTable = ({ rows, detailRows, columns, identity, actions, opened, details, category, empty, initialSort }) => createElement("div", null,
  JSON.stringify(initialSort)?.replaceAll('"', ""),
  Object.keys(category.options).map(key => createElement("i", { key, "data-current": key === category.value }, `${category.options[key]} (${category.counts[key]})`)),
  rows.length ? rows.map(row => createElement("p", { key: row.id }, identity(row).secondary, identity(row).copy && createElement("button", null, "Copy " + identity(row).copy), columns.map(column => createElement("b", { key: column.key }, column.cell?.(row) ?? column.text(row))))) : empty,
  (detailRows ?? rows).filter(row => row.id === opened).map(row => createElement("dialog", { key: row.id }, columns[0].text(row), details(row), actions(row, () => {}))))
const table = component("licenses/RequestsTable", {
  "@/components/inventory/InventoryTable": { InventoryTable: inventoryTable, CopyValue: () => null },
  "@/lib/inventory-table": { rowSubjects },
  "@/components/ui/button": component("ui/button", ui),
  "@/components/ui/badge": component("ui/badge", ui),
  "@/components/ui/search": component("ui/search", ui),
  "@/lib/dashboard-data": { awaitsApproval, isApprovedRequest },
  "@/lib/renewal-requests": renewals,
  "@/lib/request-prices": requestPrices,
  "@/lib/assigned-seats": assignedSeats,
  "./AssignedSeatsFields": { __esModule: true, default: () => null },
  "@/lib/server-clock": { useServerNow: () => Date.now() },
  "@/lib/busy": { useBusy: () => {} },
  "@/lib/datetime": { formatDateTime },
  "./catalog": { findCatalogOfferByAction: () => null },
  "./ProductMark": { ProductMark: () => null },
  "./RequestDialog": requestDialog,
  "./Requests.module.css": { __esModule: true, default: {} },
})

function PagedRequests({ actions, requestId, view, ...props }) {
  const chosen = table.requestView(view)
  const open = actions.filter(row => awaitsApproval(row) || row.status === "approved")
  const items = chosen.search ? [] : chosen.status === "open" ? open : actions
  const server = { items, counts: { open: open.length, all: actions.length }, linked: actions.find(row => row.id === requestId) }
  return createElement(table.default, { ...props, requestId, server, view: chosen })
}

const controls = component("azure/AzureControls", {
  "@/components/ui/button": component("ui/button", ui),
  "@/components/inventory/InventoryTable": { InventoryTable: inventoryTable, CopyValue: () => null },
  "@/components/ui/badge": component("ui/badge", ui),
  "@/components/ui/search": component("ui/search", ui),
  "@/lib/datetime": { formatDateTime },
  "@/lib/inventory-table": { statusCategories },
  "./Azure.module.css": { __esModule: true, default: {} },
})
const plan = { id: "plan-id", friendlyName: "Azure plan", status: "active", readAt: "2026-12-20T08:13:00Z", subscriptions: [] }
const inventory = { inventoryReadAt: "2026-12-01T10:32:00Z", inventoryStale: false, plans: [plan] }

class InternalApiError extends Error {
  constructor(status, message, retryAfter = null) {
    super(message)
    this.status = status
    this.retryAfter = retryAfter
  }
}
// The real hook needs a browser. This one only says whether a wait was given.
const useRetryWait = initial => ({ waiting: Boolean(initial), label: initial ? "Try again after 12:05" : "" })

async function render(read, scope = { access: "enabled" }, requests = []) {
  const page = component("azure/AzureSubscriptionsPage", {
    "./AzureWorkspace": component("azure/AzureWorkspace", {
      "@/components/ModuleAccessHint": accessHint, "@/lib/navigation": navigation,
      "@/lib/roles": roles, "@/components/useRetryWait": { useRetryWait },
      "@/lib/use-request-list": { useRequestList: () => ({ view: table.requestView({}, "all"),
        server: { items: requests, counts: { all: requests.length } } }) },
      "./AzureControls": controls, "./Azure.module.css": { __esModule: true, default: {} },
      "@/components/ui/button": component("ui/button", ui),
      "@/components/ui/badge": component("ui/badge", ui),
      "@/components/licenses/RequestsTable": table,
      "@/components/licenses/RequestDialog": requestDialog,
      "@/lib/datetime": { formatDateTime },
    }),
    "@/lib/internal-api": { fetchInternalJson: async path => read(path), InternalApiError },
    "@/lib/retry-wait": { retryWindow },
  })
  const stream = await renderToReadableStream(createElement(page.default, { customerId: "a/b", roles: ["Customer.Viewer"], commerceMode: "approval_required", ...scope }))
  await stream.allReady
  return new Response(stream).text()
}

test("viewers get a scoped read and can copy the child ID while the two read times stay distinct", async () => {
  const paths = []
  const html = await render(path => {
    paths.push(path)
    return { ...inventory, plans: [{ ...plan, subscriptions: [{ id: "azure-id", friendlyName: "Production", status: "suspended" }] }] }
  })
  assert.deepEqual(paths, ["/api/v1/customers/a%2Fb/azure/subscriptions"])
  assert.match(html, /azure-id.*Copy azure-id.*Production/)
  assert.match(html, /Suspended/)
  assert.match(html, /01\.12\.2026, 11:32/)
  assert.match(html, /20\.12\.2026, 09:13/)
  assert.doesNotMatch(html, /<form|Request Azure|Request reactivation|Request cancellation/)
})

test("the requests table sorts by last change and retains permitted decisions in view-only mode", async () => {
  const pending = { id: "p", actionType: "azure_plan_create", status: "blocked_provider_writes_disabled",
    updatedAt: "2026-12-19T08:13:00Z", canDecide: true, canCancel: true }
  const approved = { id: "a", actionType: "azure_subscription_create", targetAzureSubscriptionName: "R&D",
    status: "approved", updatedAt: "2026-12-20T08:13:00Z", canComplete: true, canCancel: true }
  const html = await render(() => inventory, { customers: [], roles: ["Partner.Admin"], commerceMode: "view_only" }, [pending, approved])
  assert.match(html, /key:updated,descending:true/)
  assert.match(html, /New Azure plan.*Waiting for approval.*Reject.*Approve.*R&amp;D.*Approved, to order.*Mark completed/)
  assert.match(html, /aria-label="Reject\.\.\. Azure plan"/)
  assert.match(html, /aria-label="Approve Azure plan"/)
  assert.match(html, /aria-label="Mark completed\.\.\. R&amp;D"/)
  assert.doesNotMatch(html, /Request subscription|blocked_provider_writes_disabled/)
  const viewer = await render(() => inventory, undefined, [{ ...pending, canDecide: false, canCancel: false }])
  assert.doesNotMatch(viewer, />Approve<|>Withdraw<|>Reject\.\.\.<|>Mark completed/)
})

test("missing access never loads the inventory or exposes an action", async () => {
  let reads = 0
  for (const access of ["disabled", "unavailable"]) {
    const html = await render(() => { reads++; return inventory }, { access })
    assert.match(html, access === "disabled" ? /not enabled/ : /could not be loaded/)
    assert.doesNotMatch(html, /plan-id|<button/)
  }
  const admin = await render(() => { reads++; return inventory }, { access: "disabled", roles: ["Customer.Admin"] })
  assert.match(admin, /href="\/settings\/modules"/)
  assert.equal(reads, 0)
})

test("unknown, empty inventory, empty plan and failed reads have different outcomes", async () => {
  const paths = []
  const unknown = await render(path => { paths.push(path); return { inventoryReadAt: null, plans: null } }, { customers: [] })
  assert.deepEqual(paths, ["/api/v1/admin/customers/a%2Fb/azure/subscriptions"])
  assert.match(unknown, /have not been checked yet/)
  assert.doesNotMatch(unknown, /<b>0<\/b>/)
  assert.match(await render(() => ({ ...inventory, plans: [] })), /No Azure plan in the latest inventory/)
  assert.match(await render(() => inventory), /No subscriptions under this plan/)
  const failure = await render(() => { throw new Error("private provider text") })
  assert.match(failure, /could not be loaded/)
  assert.doesNotMatch(failure, /private provider text|<b>0<\/b>|No Azure plan/)
})

test("a throttled read locks the reload button until the time Partner Center named", async () => {
  const busy = await render(() => { throw new InternalApiError(429, "Partner Center is busy.", "90") })
  assert.match(busy, /<button[^>]*disabled[^>]*>Try again after 12:05<\/button>/)
  assert.doesNotMatch(busy, /Reload page/)
  const failed = await render(() => { throw new InternalApiError(502, "Could not read.") })
  assert.match(failed, /Reload page/)
  assert.doesNotMatch(failed, /disabled/)
})

test("Azure actions depend on role, commerce mode, inventory and subscription state", async () => {
  const enabled = { access: "enabled", roles: ["Customer.LicenseManager"] }
  const read = () => ({ ...inventory, plans: [{ ...plan, subscriptions: [
    { id: "one", friendlyName: "Production", status: "active" },
    { id: "two", friendlyName: "Test", status: "suspended" },
  ] }] })
  const html = await render(read, enabled)
  for (const action of ["Request subscription", "Request suspension", "Request reactivation"])
    assert.match(html, new RegExp(action))
  assert.doesNotMatch(html, /Request Azure plan/)
  // Cancelling is offered in the details only. The browser check covers it.
  assert.doesNotMatch(html, /Request cancellation/)
  assert.match(html, /Copy two.*Test.*Request reactivation/)
  assert.doesNotMatch(html.slice(html.indexOf("Copy two")), /Request cancellation|Request suspension/)
  assert.match(await render(() => ({ ...inventory, plans: [] }), enabled), /Request Azure plan/)
  assert.doesNotMatch(await render(() => ({ inventoryReadAt: null, plans: null }), enabled), /Request Azure plan|Request subscription/)
  for (const scope of [{ ...enabled, commerceMode: "view_only" }, { customers: [], roles: ["Partner.DeviceOperator"] }]) {
    const readOnly = await render(read, scope)
    assert.match(readOnly, /Requests/)
    // The action column stays defined, otherwise a saved layout that names it would be reset.
    assert.match(readOnly, /Copy two.*<b>—<\/b>/)
    assert.doesNotMatch(readOnly, /Request subscription|Request suspension|Request cancellation|Request reactivation/)
  }
})

test("only partners see the manual check note for an unchecked offer", async () => {
  for (const audience of ["admin", "customer"]) {
    for (const offerChecked of [false, true, null, undefined]) {
      const row = { id: "linked", actionType: "buy", status: "approved", updatedAt: "2026-12-19T08:13:00Z", offerChecked }
      const stream = await renderToReadableStream(createElement(PagedRequests, { audience, requestId: row.id, actions: [row] }))
      const html = await new Response(stream).text()
      assert.equal(html.includes("Estimated today"), audience === "admin")
      assert.equal(html.includes("Check the offer before ordering."), audience === "admin" && offerChecked === false)
      const closed = await new Response(await renderToReadableStream(createElement(PagedRequests, { audience, actions: [row] }))).text()
      assert.doesNotMatch(closed, /Estimated today|Checking today’s price/)
      assert.equal(closed.includes("Offer not checked"), audience === "admin" && offerChecked === false)
    }
  }
})

test("assigned seats show as not known or entered by staff, and never in the customer view", async () => {
  const row = { id: "reduce", actionType: "change_quantity", status: "approved", updatedAt: "2026-12-19T08:13:00Z",
    seatEvidence: { purchasedSeats: 10, requestedTotal: 6, assigned: null, belowAssigned: false, canEdit: true } }
  const draw = async (audience, seatEvidence) => new Response(await renderToReadableStream(createElement(PagedRequests,
    { audience, requestId: row.id, actions: [{ ...row, seatEvidence }] }))).text()
  const unknown = await draw("admin", row.seatEvidence)
  assert.match(unknown, /Assigned seats not known/)
  assert.match(unknown, /Enter assigned seats\.\.\./)
  assert.doesNotMatch(unknown, /Below assigned seats|Remove assigned seats/)
  const entry = { seats: 8, readAt: "2026-12-01T08:00:00Z", enteredAt: "2026-12-01T08:01:00Z", enteredBy: "Robin Admin", olderThanSevenDays: true }
  const below = await draw("admin", { ...row.seatEvidence, assigned: entry, belowAssigned: true })
  assert.match(below, /8 · entered by staff/)
  assert.match(below, /older than seven days/)
  assert.match(below, /Below assigned seats/)
  assert.match(below, /Correct assigned seats\.\.\./)
  const closed = await draw("admin", { ...row.seatEvidence, assigned: entry, canEdit: false })
  assert.doesNotMatch(closed, /assigned seats\.\.\./)
  // The API sends customers nothing. The table would not show it to them either.
  assert.doesNotMatch(await draw("customer", { ...row.seatEvidence, assigned: entry, belowAssigned: true }), /assigned seats|entered by staff/i)
})

test("a request link expands only the named row from the scoped list", async () => {
  const row = { actionType: "buy", status: "approved", updatedAt: "2026-12-19T08:13:00Z" }
  const stream = await renderToReadableStream(createElement(PagedRequests, {
    audience: "admin", requestId: "linked", actions: [
      { ...row, id: "other", confirmationNote: "Other note" },
      { ...row, id: "linked", confirmationNote: "Selected note" },
    ],
  }))
  const html = await new Response(stream).text()
  assert.match(html, /<dialog>.*Selected note/)
  assert.doesNotMatch(html, /Other note/)
})

test("Orders defaults to open work, shows customer names and keeps finished direct links visible", async () => {
  const request = { customerId: "a", customerName: "Alpine", actionType: "buy", updatedAt: "2026-12-19T08:13:00Z" }
  const actions = [
    { ...request, id: "waiting", status: "draft", productTitle: "Training" },
    { ...request, id: "ready", status: "approved", productTitle: "Accounts" },
    { ...request, id: "done", status: "executed", productTitle: "Office", confirmationNote: "Delivered" },
  ]
  const renderOrders = async (rows, requestId) => new Response(await renderToReadableStream(createElement(PagedRequests, {
    audience: "admin", actions: rows, allCustomers: true, requestId,
  }))).text()
  const html = await renderOrders(actions)
  assert.match(html.replaceAll("<!-- -->", ""), /data-current="true">Open \(2\)/)
  assert.match(html, /Training.*Alpine.*Accounts/)
  assert.doesNotMatch(html, /Office|Delivered/)
  assert.match(await renderOrders(actions, "done"), /Office.*Delivered/)
  assert.match(await renderOrders([actions[2]]), /Show all requests/)
})

test("a decision counts only while the request is unchanged and the right remains", () => {
  const row = { id: "a1", customerId: "a", status: "pending_approval", updatedAt: "2026-12-19T08:13:00Z", canDelete: true, canDecide: true }
  assert.equal(table.stillOpen([row], row, "delete"), true)
  assert.equal(table.stillOpen([{ ...row }], row, "reject"), true)
  for (const now of [{ ...row, status: "rejected" }, { ...row, updatedAt: "2026-12-19T08:14:00Z" }, { ...row, canDelete: false },
    { ...row, customerId: "b" }]) assert.equal(table.stillOpen([now], row, "delete"), false)
  assert.equal(table.stillOpen([], row, "delete"), false)
  assert.equal(table.stillOpen([row], row, "complete"), false)
})

test("an open dialog takes over a reading that was recorded, replaced or removed meanwhile", () => {
  const evidence = { purchasedSeats: 10, requestedTotal: 6, assigned: null, belowAssigned: false, canEdit: true }
  const row = { id: "r", customerId: "a", status: "approved", canComplete: true, updatedAt: "2026-12-19T08:13:00Z", seatEvidence: evidence }
  const entry = { seats: 8, readAt: "2026-12-19T09:00:00Z", enteredAt: "2026-12-19T09:01:00Z" }
  const recorded = { ...row, seatEvidence: { ...evidence, assigned: entry, belowAssigned: true } }
  const corrected = { ...recorded, seatEvidence: { ...recorded.seatEvidence, assigned: { ...entry, enteredAt: "2026-12-19T09:05:00Z" } } }
  for (const [now, before] of [[recorded, row], [corrected, recorded], [row, recorded]]) {
    // The request itself did not change, so the decision stays open and only shows the new row.
    assert.ok(table.stillOpen([now], before, "complete"))
    assert.equal(table.replacedRow([now], before), now)
  }
  assert.equal(table.replacedRow([{ ...recorded }], recorded), null)
})

test("the entry names the subscription and offers the current time without submitting", async () => {
  const fields = component("licenses/AssignedSeatsFields", { "@/components/ui/button": component("ui/button", ui),
    "@/lib/assigned-seats": assignedSeats, "./Requests.module.css": { __esModule: true, default: {} } })
  const html = (await new Response(await renderToReadableStream(createElement(fields.default,
    { value: {}, now: Date.now(), subscriptionId: "sub-2", onChange: () => {} }))).text()).replaceAll("<!-- -->", "")
  assert.match(html, /subscription sub-2\. If you only have one number for several subscriptions of this product, leave it empty\./)
  assert.match(html, /<button[^>]*type="button"[^>]*>Use current time</)
})

test("completion survives a newer matching read but closes if Orders loses the evidence", () => {
  const request = { id: "seats", customerId: "a", status: "approved", canComplete: true, updatedAt: "2026-12-19T08:13:00Z" }
  const visible = { ...request, alreadyVisible: { observed: "14 seats", readAt: "2026-12-19T09:00:00Z" } }
  assert.ok(table.stillOpen([visible], visible, "complete"))
  assert.ok(!table.stillOpen([request], visible, "complete"))
  const next = { ...visible, alreadyVisible: { ...visible.alreadyVisible, readAt: "2026-12-19T10:00:00Z" } }
  assert.ok(table.stillOpen([next], visible, "complete"))
  assert.ok(!table.stillOpen([{ ...next, alreadyVisible: { ...next.alreadyVisible, observed: "15 seats" } }], visible, "complete"))
})

test("unknown filters in the address fall back to the open requests", async () => {
  for (const value of ["__proto__", "constructor", "nothing"]) {
    const done = { id: "done", customerId: "a", actionType: "buy", status: "executed", confirmationNote: "Delivered", updatedAt: "2026-12-19T08:13:00Z" }
    const linked = await renderToReadableStream(createElement(PagedRequests, {
      audience: "admin", actions: [done], requestId: "done", view: { status: value, type: value, keep() {} },
    }))
    assert.match(await new Response(linked).text(), /Delivered/)
    const stream = await renderToReadableStream(createElement(PagedRequests, { audience: "admin", actions: [], view: { status: value, type: value, keep() {} } }))
    assert.match((await new Response(stream).text()).replaceAll("<!-- -->", ""), /data-current="true">Open \(0\)/)
  }
})

test("customer decisions distinguish approval from completion and show only recorded steps", async () => {
  for (const [status, message] of [["approved", "Awaiting order"], ["rejected", "Reason"],
    ["cancelled", "Withdrawn"], ["failed", "Failure reason"], ["executed", "Completed"]]) {
    const row = { id: "linked", status, customerName: "Hidden customer", actionType: "buy", createdAt: "2026-07-12T08:13:00Z",
      decidedAt: "2026-12-19T08:13:00Z", decidedByDisplayName: "Your partner", decisionNote: "Note from partner", failureReason: "Check request" }
    const html = await new Response(await renderToReadableStream(createElement(PagedRequests, {
      audience: "customer", requestId: row.id, actions: [row], view: { status: "all", search: "unrelated" },
    }))).text()
    assert.ok(html.includes(message))
    assert.match(html, /12.07.2026, 10:13.*Your partner.*19.12.2026, 09:13.*Note from partner.*Next step/)
    assert.doesNotMatch(html, /Hidden customer|Approved, to order|In progress/)
    if (status === "approved") assert.doesNotMatch(html.split("<dialog>")[1], /Completed/)
  }
})

function ordersRoute({ admin, role, shell, enabled = true, azureEnabled = false, requestId = "r&2", paths }) {
  const me = { roles: [role], customerId: admin ? undefined : "own" }
  const route = component(`../app/${admin ? "(admin)/msp" : "(customer)"}/orders/page`, {
    "next/navigation": { redirect: path => { throw new Error("redirect " + path) } },
    "@/components/PortalShell": { default: "shell" },
    "@/components/CustomerUnavailable": { default: "unavailable" },
    "@/components/licenses/OrdersPage": { default: "orders" },
    "@/components/ModuleAccessHint": accessHint,
    "@/lib/roles": roles,
    "@/lib/navigation": navigation,
    "@/lib/page-session": { requirePageSession: async () => ({ user: me }) },
    "@/lib/internal-api": { portalAccess: async () => ({ me, roles: me.roles }) },
    "@/lib/partner-scope": { loadPartnerShell: async (_, options) => {
      assert.equal(options.allCustomers, true)
      return { me, hasCustomers: true, ...shell }
    } },
    "@/lib/overview-loader": {
      loadModuleAccess: async () => ({ licensesEnabled: enabled, azureEnabled }),
      loadOptionalJson: async path => {
        paths.push(path)
        if (path.endsWith("capabilities")) return { data: { canManageActions: true, commerceMode: "self_service" } }
        return { data: [] }
      },
    },
  })
  return route.default({ searchParams: Promise.resolve({ customerId: "other", requestId }) })
}

test("partner Orders refuses device operators and unavailable selections before reading any list", async () => {
  const paths = []
  const customers = [{ id: "c", status: "active", licensesCommerceMode: "approval_required" }]
  const actor = { admin: true, role: "Partner.Admin", paths }
  await assert.rejects(ordersRoute({ ...actor, role: "Partner.DeviceOperator" }), /redirect \/dashboard/)
  for (const shell of [{ customers, unavailableId: "other" }, { customers, customersUnavailable: true },
    { customers, customerId: "missing" }, { customers: [{ ...customers[0], status: "suspended" }], customerId: "c" }]) {
    const page = await ordersRoute({ ...actor, shell })
    assert.equal(page.props.title, "Orders")
  }
  assert.deepEqual(paths, [])
  const all = await ordersRoute({ ...actor, shell: { customers: [] } })
  assert.equal(all.props.active, "orders")
  assert.equal(all.props.allCustomers, true)
  assert.equal(all.props.children.props.newOrderHref, undefined)
  assert.equal(all.props.children.props.requestId, undefined)
  const requestId = "3f0b1a52-5c1d-4c7e-9a55-0d6a4f0c9b11"
  assert.equal((await ordersRoute({ ...actor, requestId, shell: { customers } })).props.children.props.requestId, requestId)
  assert.equal(all.props.children.props.allCustomers, true)
  assert.deepEqual(paths, [])
  const one = await ordersRoute({ ...actor, shell: { customers, customerId: "c" } })
  assert.equal(one.props.children.props.newOrderHref, "/msp/licenses?customerId=c")
  assert.equal(one.props.children.props.customerId, "c")
  assert.deepEqual(paths, [])
})

test("customer Orders uses the signed-in customer and requires module and role access", async () => {
  const paths = []
  const viewer = { admin: false, role: "Customer.Viewer", paths }
  await ordersRoute({ ...viewer, enabled: false })
  await ordersRoute({ ...viewer, role: "Customer.DeviceOperator" })
  assert.deepEqual(paths, [])
  const view = await ordersRoute(viewer)
  assert.equal(view.props.children.props.newOrderHref, undefined)
  assert.equal(view.props.children.props.requestId, "r&2")
  const manager = await ordersRoute({ ...viewer, role: "Customer.LicenseManager" })
  assert.equal(manager.props.children.props.newOrderHref, "/licenses")
  assert.equal(view.props.children.props.customerId, "own")
  assert.ok(paths.every(path => path.endsWith("/capabilities")))
  assert.ok(paths.every(path => path.startsWith("/api/v1/customers/own/")))
})

test("customer mail links open finished Azure requests for Azure-only customers", async () => {
  const paths = []
  const viewer = { admin: false, role: "Customer.LicenseManager", enabled: false, azureEnabled: true, paths }
  await ordersRoute({ ...viewer, role: "Customer.DeviceOperator" })
  assert.deepEqual(paths, [])
  const page = await ordersRoute(viewer)
  assert.deepEqual(paths, [])
  const props = page.props.children.props
  assert.equal(page.props.active, "orders")
  assert.equal(props.azure, true)
  assert.equal(props.requestId, "r&2")
  const html = await new Response(await renderToReadableStream(createElement(PagedRequests, {
    ...props, actions: [{ customerId: "own", id: props.requestId, actionType: "azure_plan_create", status: "executed",
      updatedAt: "2026-12-19T08:13:00Z", decisionNote: "Finished the request" }],
  }))).text()
  assert.match(html, /<dialog>.*Finished the request/)
})

test("the Azure sync page shows stored failures in every state and nothing stray without one", async () => {
  const page = component("billing/AzureUsage", {
    "next/navigation": { useSearchParams: () => new URLSearchParams("tab=usage") },
    "@/components/ui/button": component("ui/button", ui),
    "@/lib/server-clock": { useServerNow: () => Date.parse("2026-12-30T00:00:00Z") },
    "@/lib/billing": billing, "@/lib/navigation": navigation, "@/lib/source": source, "@/lib/azure-sync": azureSync,
    "../azure/Costs.module.css": {},
  }).default
  const draw = async initial => new Response(await renderToReadableStream(createElement(page, { initial, preview: true }))).text()
  const base = { enabled: true, stale: false, problem: null, message: null, lastAttemptAt: "2026-12-26T03:00:00Z", lastSuccessAt: "2026-12-26T03:00:00Z", nextAttemptAt: "2026-12-27T03:00:00Z", months: [], failedPeriods: [] }
  const healthy = await draw({ ...base, state: "ok" })
  assert.doesNotMatch(healthy, />0<|role="alert"/)
  assert.doesNotMatch(healthy, /<\/div>0/)
  const failed = { period: "current", problem: "invalid", stage: "manifest", reason: null, message: "Fixed text.", nextAttemptAt: null, failedAt: "2026-12-26T03:08:00Z", failedVersion: "0.4.20" }
  for (const [state, alert] of [["failed", true], ["running", false], ["waiting", false]]) {
    const html = await draw({ ...base, state, failedPeriods: [failed] })
    assert.match(html, /Fixed text\..*with version 0\.4\.20/s)
    assert.equal(html.includes('role="alert"'), alert)
  }
  assert.match(await draw({ ...base, state: "running", backgroundJobs: false }), /Earliest next check<strong>Not scheduled/)
  const partial = await draw(syncDemo("partial"))
  assert.match(partial, /Current-month estimates are available/)
  assert.match(partial, /href="\?tab=azure&amp;month=2026-12"/)
  assert.match(partial, /Previous month.*Microsoft is preparing/s)
  assert.doesNotMatch(partial, /Never|Last successful sync|24.12.2026/)
  assert.match(await draw(syncDemo("invoice-first")), /reading Microsoft invoices first/)
})

test("only partner reports check for unfinished syncs and take the progress marker before loading figures", async () => {
  const paths = []
  const pending = syncDemo("partial")
  const report = component("billing/AzureReport", {
    "@/lib/azure-sync": azureSync, "@/lib/billing": billing,
    "@/components/azure/AzureCosts": { default: "report" },
    "@/lib/overview-loader": { loadOptionalJson: async path => {
      paths.push(path)
      return { data: path.endsWith("/sync") ? pending : {} }
    } },
  }).default
  const input = { customerId: "own", query: { month: "2026-12" } }
  assert.equal((await report({ ...input, admin: false })).props.watch, null)
  assert.deepEqual(paths, ["/api/v1/customers/own/azure/costs?month=2026-12"])
  paths.length = 0
  assert.equal((await report({ ...input, admin: true })).props.watch, azureSync.reportWatch(pending))
  assert.deepEqual(paths, ["/api/v1/admin/billing/azure-costs/sync", "/api/v1/admin/customers/own/azure/costs?month=2026-12"])
})

test("Orders offers reopening and closing an approved license in both the row and drawer", async () => {
  const request = { id: "local", customerId: "a", productTitle: "Sketch", actionType: "buy", updatedAt: "2026-12-19T08:13:00Z" }
  const renderOrders = async (item, audience = "admin") => new Response(await renderToReadableStream(createElement(PagedRequests, {
    actions: [item], audience, requestId: item.id, view: { status: "all" },
  }))).text()
  const done = { ...request, status: "executed", canReopen: true }
  assert.equal((await renderOrders(done)).match(/aria-label="Reopen request\.\.\. for Sketch"/g)?.length, 2)
  assert.ok(table.stillOpen([done], done, "reopen"))
  assert.ok(!table.stillOpen([{ ...done, canReopen: false }], done, "reopen"))
  const reopened = { ...request, status: "approved", reopened: true, canReportIncomplete: true, canComplete: true, decisionNote: "Please check again." }
  const open = await renderOrders(reopened)
  assert.equal(open.match(/aria-label="Could not complete\.\.\. request for Sketch"/g)?.length, 2)
  assert.match(open, /Reopened.*Please check again\./)
  assert.doesNotMatch(open, />Approve<|Reject\.\.\.|Reopen request/)
  assert.ok(table.stillOpen([reopened], reopened, "reject"))
  assert.ok(!table.stillOpen([reopened], done, "reopen"))
  assert.ok(!table.stillOpen([reopened], reopened, "approve"))
  const closed = { ...request, status: "rejected", decisionNote: "Please choose a new offer." }
  assert.match(await renderOrders({ ...closed, couldNotComplete: true }), /Could not complete.*Reason.*Please choose a new offer\./)
  assert.doesNotMatch(await renderOrders(closed), /Could not complete/)
  assert.match(await renderOrders(closed, "customer"), /Rejected.*Please choose a new offer\./)
  const outcome = await renderOrders({ ...closed, couldNotComplete: true }, "customer")
  assert.match(outcome, /Your partner could not complete your approved request.*Reason.*Please choose a new offer./)
  assert.doesNotMatch(outcome.slice(outcome.indexOf("<dialog")), /Rejected/)
  const target = await renderOrders({ ...reopened, actionType: "change_quantity", requestedSeatDelta: 5, expectedTotal: 15 })
  assert.match(target, /15 total.*Expected seats.*15/)
  assert.doesNotMatch(target, />\+5</)
  assert.doesNotMatch(await renderOrders(done, "customer"), /Reopen request/)
})
