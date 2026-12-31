import assert from "node:assert/strict"
import fs from "node:fs"
import { createRequire } from "node:module"
import { test } from "node:test"
import vm from "node:vm"
import { createElement } from "react"
import { renderToStaticMarkup } from "react-dom/server"
import ts from "typescript"
import * as reactQuery from "@tanstack/react-query"
import * as access from "../lib/client-secrets/access.mjs"
import * as navigation from "../lib/navigation.ts"

const require = createRequire(import.meta.url)

function load(path, modules, globals = {}) {
  const filename = new URL(path, import.meta.url)
  const { outputText } = ts.transpileModule(fs.readFileSync(filename, "utf8"), {
    compilerOptions: { module: ts.ModuleKind.CommonJS, jsx: ts.JsxEmit.ReactJSX },
  })
  const exports = {}
  vm.runInNewContext(outputText, { ...globals, exports, process: { env: { STYRIMP_VERSION: "9.8.7" } }, require: (name) => modules[name] ?? require(name) }, { filename: filename.pathname })
  return exports
}

const stub = (attribute) => ({ __esModule: true, default: () => createElement("div", { [attribute]: true }) })
const utils = require("../lib/utils.ts")
const accountMenu = load("../components/AccountMenu.tsx", { "@/components/SignOutButton": stub("data-sign-out"), "@/components/ThemeToggle": stub("data-theme-toggle") })
const attentionModules = { "@/lib/registration-drafts": require("../lib/registration-drafts.ts"), "./Software": { useSoftwareAlerts: items => items }, "@tanstack/react-query": reactQuery, "@/lib/overview-attention": require("../lib/overview-attention.ts"), "@/lib/silenced-alerts": require("../lib/silenced-alerts.ts") }
const attentionPanel = load("../components/AttentionPanel.tsx", {
  "./client-secrets/ClientSecretExpiryWarning": { useSecretWarnings: (_, status) => ({ warnings: status?.credentials ?? [] }) },
  "@/types/client-secrets": require("../types/client-secrets.ts"),
  "@/lib/client-secrets/presentation": require("../lib/client-secrets/presentation.ts"),
  ...attentionModules, "@/components/ui/useBackdropDismiss": load("../components/ui/useBackdropDismiss.ts", { "@/lib/backdrop-dismiss": require("../lib/backdrop-dismiss.ts") }),
  "@/components/ui/overlay-guard": load("../components/ui/overlay-guard.tsx", {}),
  "@/components/AttentionList": load("../components/AttentionList.tsx", attentionModules),
  "@/lib/navigation": navigation,
})
const shellModule = load("../components/PortalShell.tsx", {
  "@/lib/datetime": require("../lib/datetime.ts"),
  "@/components/AlertProvider": load("../components/AlertProvider.tsx", attentionModules),
  "@/components/RememberCustomer": stub("data-remember-customer"),
  "@/components/ReturnToOverview": { __esModule: true, default: ({ href }) => createElement("a", { "data-return": href }) },
  "@/components/ConsoleCustomerSwitcher": { __esModule: true, default: ({ customers, customerId, allCustomers }) =>
    createElement("button", { "data-switcher": customers.find(item => item.id === customerId)?.name ?? (allCustomers ? "All customers" : "none") }) },
  "@/components/nav-icons": load("../components/nav-icons.ts", {}),
  "@/lib/client-secrets/access.mjs": access, "@/lib/navigation": navigation, "@/lib/utils": utils,
  "@/components/client-secrets/ClientSecretExpiryWarning": stub("data-expiry-warning"),
  "@/components/Brand": stub("data-brand"), "@/components/CommandPalette": stub("data-command-palette"),
  "@/components/AccountMenu": accountMenu, "@/components/AttentionPanel": attentionPanel,
  "@/components/SidebarFrame": { __esModule: true, default: ({ brand, children, footer }) => createElement("aside", null, brand, children, footer) },
})

function shell(roles, options = {}) {
  return renderToStaticMarkup(createElement(shellModule.default, {
    variant: "admin", active: "customers", me: { displayName: "Preview User", roles }, ...options,
  }, createElement("div", { "data-page-content": true })))
}

test("partner admins get one settings link and the expiry warning before the page content", () => {
  const html = shell(["Partner.Admin"])
  assert.equal((html.match(/href="\/msp\/settings"/g) ?? []).length, 1)
  assert.ok(html.indexOf("data-expiry-warning") > html.indexOf("</aside>"))
  assert.ok(html.indexOf("data-expiry-warning") < html.indexOf("data-page-content"))
  assert.match(html, /data-brand/)
  assert.match(html, /Version 9\.8\.7/)
  // The license is no destination of the menu. It sits beside the version.
  assert.ok(html.indexOf('href="/legal"') > html.indexOf("</nav>"))
})

test("other roles and customer shells show neither settings nor the warning", () => {
  for (const roles of [[], ["Partner.DeviceOperator"], ["Customer.Viewer"], ["Customer.DeviceOperator"], ["partner.admin"]]) {
    assert.doesNotMatch(shell(roles), /href="\/msp\/settings|data-expiry-warning/)
  }
  assert.doesNotMatch(shell(["Partner.Admin"], { variant: "customer" }), /href="\/msp|data-expiry-warning/)
})

test("exactly the active page is marked, and every module has a page", () => {
  const html = shell(["Partner.Admin"], { active: "orders" })
  assert.equal((html.match(/aria-current="page"/g) ?? []).length, 1)
  assert.match(html, /portal-nav-link-active" href="\/msp\/orders" aria-current="page"/)
  assert.doesNotMatch(html, /portal-nav-link-disabled/)
})

test("Azure navigation needs explicit access in the customer portal and keeps partner scope", () => {
  const viewer = { variant: "customer", active: "azure", licensesEnabled: true }
  assert.doesNotMatch(shell(["Customer.Viewer"], viewer), /href="\/azure"/)
  assert.match(shell(["Customer.Viewer"], { ...viewer, azureEnabled: true }), /href="\/azure" aria-current="page"/)
  assert.doesNotMatch(shell(["Partner.DeviceOperator"], { customerId: "a" }), /portal-nav-rest|Licenses|Orders|Billing/)
  assert.match(shell(["Partner.Admin"], { active: "azure", customerId: "a" }), /href="\/msp\/azure\?customerId=a" aria-current="page"/)
})

test("only a partner administrator is offered the way back to Overview, and never on Overview itself", () => {
  assert.match(shell(["Partner.Admin"]), /data-return="\/msp\/overview\?customerId=all"/)
  assert.doesNotMatch(shell(["Partner.Admin"], { active: "overview" }), /data-return/)
  assert.doesNotMatch(shell(["Partner.DeviceOperator"]), /data-return/)
  assert.doesNotMatch(shell(["Customer.Admin"], { variant: "customer" }), /data-return/)
})

test("customer scope stays in the partner shell on global pages and only validated choices are remembered", () => {
  const me = { userId: "local-user", roles: ["Partner.Admin"] }
  for (const active of ["settings", "customers", "activity"]) {
    const options = { me, active, customers: [{ id: "c2", name: "Example tenant" }] }
    const selected = shell(me.roles, { ...options, customerId: "c2" })
    if (active === "settings") {
      assert.match(selected, /portal-context">MSP settings/)
      assert.match(selected, /MSP settings · All customers/)
      assert.doesNotMatch(selected, /data-switcher/)
    } else assert.match(selected, /portal-context"><button data-switcher="Example tenant"/)
    assert.match(selected, /data-remember-customer/)
    for (const path of ["overview", "devices/autopilot", "customers", "settings"])
      assert.ok(selected.includes(`href="/msp/${path}?customerId=c2"`))
    const invalid = shell(me.roles, { ...options, unavailableId: "absent" })
    assert.doesNotMatch(invalid, /data-remember-customer/)
    if (active === "settings") continue
    assert.match(invalid, /data-switcher="none"/)
    assert.match(shell(me.roles, { me, active, customers: [], unavailableId: "absent" }), /Customer unavailable/)
    assert.match(shell(me.roles, { ...options, allCustomers: true }), /data-switcher="All customers"/)
    assert.match(invalid, /overview\?customerId=absent/)
  }
})

test("the session cookie carries just the validated ID through Settings and is rechecked on return", async () => {
  const document = {}
  const location = { protocol: "https:", href: "https://console.example.test/msp/licenses?tab=shop#cart" }
  const selection = require("../lib/customer-selection.ts")
  const remember = load("../components/RememberCustomer.tsx", {
    react: { useEffect: effect => effect() }, "@/lib/customer-selection": selection, "@/lib/navigation": require("../lib/navigation.ts"),
    "next/navigation": { useSearchParams: () => null },
  }, { document, URL, location, setTimeout: run => run(), window: { history: { replaceState: (_, __, url) => { location.href = String(url) } } } }).default
  const me = { userId: "user-1" }
  const customers = [{ id: "00000000-0000-0000-0000-000000000001", name: "First" }, { id: "00000000-0000-0000-0000-000000000002", name: "Second" }]
  remember({ ...me, customerId: customers[1].id })
  assert.equal(document.cookie, selection.customerCookie(me.userId) + "=00000000-0000-0000-0000-000000000002; Path=/msp; SameSite=Lax; Secure")
  // The address keeps this tab on its customer when another tab chooses a different one.
  assert.equal(location.href, "https://console.example.test/msp/licenses?tab=shop&customerId=00000000-0000-0000-0000-000000000002#cart")
  remember({ ...me, customerId: "00000000-0000-0000-0000-000000000001" })
  assert.match(location.href, /customerId=00000000-0000-0000-0000-000000000002/)
  remember({ ...me, customerId: "00000000-0000-0000-0000-000000000002" })
  const { loadPartnerShell, loadPartnerScope } = load("../lib/partner-scope.ts", {
    "next/headers": { headers: () => new Headers({ cookie: document.cookie.split(";")[0] }) },
    "@/lib/customer-selection": selection, "@/lib/internal-api": { loadMe: () => me },
    "@/lib/overview-loader": { loadOptionalJson: path => {
      assert.match(path, /^\/api\/v1\/admin\/customers\/selection\?customerId=/)
      const id = path.split("=")[1]
      return { data: { customer: customers.find(c => c.id === id) ?? null, hasCustomers: customers.length > 0 } }
    } },
  })
  assert.equal((await loadPartnerShell({ searchParams: Promise.resolve({}) })).customerId, "00000000-0000-0000-0000-000000000002")
  assert.equal((await loadPartnerScope("00000000-0000-0000-0000-000000000001")).customer.id, "00000000-0000-0000-0000-000000000001")
  customers.pop()
  assert.equal((await loadPartnerScope()).problem, "unknown")
  const all = await loadPartnerShell({ searchParams: Promise.resolve({ customerId: "all" }) }, { allCustomers: true })
  assert.equal(all.hasCustomers, true)
  assert.equal(all.customers.length, 0)
  assert.equal(all.unavailableId, undefined)
  assert.equal((await loadPartnerScope(["invalid"])).problem, "unknown")
  customers.pop()
  assert.equal((await loadPartnerScope()).problem, "empty")
})

test("customer access and verification proxies require the exact admin role and origin", async () => {
  const origin = "https://console.example.test"
  const path = "/api/v1/admin/customers/example/reactivate"
  for (const [role, source, status] of [["Partner.Admin", origin, 200], ["Partner.DeviceOperator", origin, 403],
    ["partner.admin", origin, 403], ["Partner.Admin", "https://elsewhere.example.test", 403]]) {
    const { customerAction } = load("../app/api/admin/customers/customer-action.ts", {
      "next/server": { NextResponse: Response }, "@/lib/settings-access": require("../lib/settings-access.ts"),
      "@/lib/auth": { safeAuth: () => ({ user: { roles: [role] } }) },
      "@/lib/server-api": { proxyToPlatformApi: (_, route, options) => {
        assert.equal(route, path)
        assert.equal(options.method, "POST")
        return new Response()
      } },
    })
    const response = await customerAction({ url: origin + path, headers: new Headers({ host: "console.example.test", origin: source }) }, path)
    assert.equal(response.status, status)
  }
})

test("request estimates pass through the billing proxy only for an exact partner administrator GET", async () => {
  const action = ["customers", "abc", "requests", "def", "estimate"]
  for (const [method, role, status] of [["GET", "Partner.Admin", 200], ["POST", "Partner.Admin", 404],
    ["GET", "partner.admin", 403], ["GET", "Customer.Admin", 403], ["GET", "Partner.DeviceOperator", 403]]) {
    const forwarded = []
    const route = load("../app/api/v1/admin/billing/[...action]/route.ts", {
      "next/server": { NextResponse: Response }, "@/lib/client-secrets/access.mjs": access,
      "@/lib/auth": { safeAuth: () => ({ user: { roles: [role] } }) },
      "@/lib/server-api": { proxyToPlatformApi: (_, path) => { forwarded.push(path); return new Response() } },
    })
    const response = await route[method]({ method, nextUrl: { search: "" } }, { params: Promise.resolve({ action }) })
    assert.equal(response.status, status)
    assert.deepEqual(forwarded, status === 200 ? ["/api/v1/admin/billing/customers/abc/requests/def/estimate"] : [])
    if (status === 200) assert.equal(response.headers.get("Cache-Control"), "no-store")
  }
})

test("the account menu names the user and role and holds the appearance and sign-out controls", () => {
  const html = shell(["Partner.DeviceOperator"])
  const menu = html.slice(html.indexOf('id="account-menu"'), html.indexOf("</header>"))
  assert.match(html, /popoverTarget="account-menu"/i)
  // The panel has a role and a name, and the button says what it controls.
  assert.match(html, /aria-controls="account-menu"[^>]*aria-expanded="false"[^>]*aria-label="Account of /)
  assert.match(menu, /^id="account-menu"[^>]*role="group"[^>]*aria-label="Account"/)
  assert.match(menu, /<strong>Preview User<\/strong><span>Partner device operator<\/span><\/p>/)
  for (const accountMethod of ["Signed in as staff", "Your organisation's account"]) {
    const me = { roles: ["Customer.Viewer"], displayName: "Preview User", accountMethod }
    assert.ok(shell(me.roles, { variant: "customer", me }).includes(accountMethod.replace("'", "&#x27;")))
  }
  assert.match(menu, /data-theme-toggle/)
  assert.match(menu, /data-sign-out/)
  assert.doesNotMatch(html.slice(0, html.indexOf("</aside>")), /data-theme-toggle|data-sign-out/)
})

test("the bell opens the attention dialog and counts the actual rows", () => {
  const attention = { items: [
    { id: "a", text: "One order is waiting.", state: "attention", action: "Review requests", href: "/orders" },
    { id: "b", text: "Sync failed.", state: "error", action: "Check sync", href: "/sync" },
  ] }
  const html = shell(["Partner.Admin"], { attention, customerId: "c1" })
  assert.match(html, /aria-label="Needs your attention: 2" aria-haspopup="dialog"/)
  assert.match(html, /<dialog[^>]*class="attention-panel"/)
  assert.ok(html.indexOf("Sync failed.") < html.indexOf("One order is waiting."))
  assert.doesNotMatch(shell(["Partner.Admin"]), /topbar-count|Nothing needs your attention/)
  assert.match(shell(["Partner.Admin"], { attention: { items: [] } }), /Nothing needs your attention/)
})

test("settings is in the side navigation only", () => {
  const html = shell(["Partner.Admin"], { active: "settings" })
  assert.match(html.slice(0, html.indexOf("</aside>")), /portal-nav-link-active" href="\/msp\/settings" aria-current="page"/)
  assert.doesNotMatch(html.slice(html.indexOf("<header")), /Settings/)
})

test("an unresolved scope never offers the cross-customer summary or a false all-clear", () => {
  for (const options of [{ active: "devices", customers: [] }, { variant: "customer", active: "overview" }]) {
    const html = shell(["Partner.Admin"], options)
    assert.match(html, /Alerts could not be loaded. Choose an available customer/)
    assert.doesNotMatch(html, /All customers|Nothing needs your attention|Refresh alerts/)
  }
})

test("search treats punctuation as text, highlights each match and exposes clear only with a query", () => {
  const { SearchField, Match } = load("../components/ui/search.tsx", {})
  const render = value => renderToStaticMarkup(createElement(SearchField, { value, label: "Search products", placeholder: "Search", onChange() {} }))
  assert.doesNotMatch(render(""), /Clear search/)
  assert.match(render("C++"), /aria-label="Clear search"/)
  const html = renderToStaticMarkup(createElement(Match, { text: "STYRIMP [A] and [a]", query: "[a]" }))
  assert.equal(html, "STYRIMP <mark>[A]</mark> and <mark>[a]</mark>")
})

test("numeric table sorting is stable, leaves the input intact and labels the active header", () => {
  const { useTableSort } = load("../components/ui/table-sort.tsx", {})
  const values = [null, 2, 10, 0]
  function Table() {
    const sort = useTableSort({ column: "seats", descending: true })
    const rows = sort.order(values, { seats: value => value })
    assert.deepEqual(Array.from(rows), [10, 2, 0, null])
    return createElement("table", null, createElement("thead", null, createElement("tr", null, sort.header("name", "Name"), sort.header("seats", "Seats"))))
  }
  const html = renderToStaticMarkup(createElement(Table))
  assert.deepEqual(values, [null, 2, 10, 0])
  assert.equal((html.match(/aria-sort=/g) || []).length, 1)
  assert.match(html, /scope="col" aria-sort="descending"/)
})

test("the bell never counts possibly silenced rows in the initial response", () => {
  const html = shell(["Partner.Admin"], { me: { userId: "first", roles: ["Partner.Admin"] }, customerId: "c1",
    attention: { items: [{ id: "c1:requests:2", text: "A private alert.", state: "attention", action: "Review requests", href: "/orders" }] } })
  assert.match(html, /Checking for alerts/)
  assert.doesNotMatch(html, /topbar-count|A private alert|Nothing needs your attention/)
})

test("partner navigation follows the shared order and omits inaccessible groups", () => {
  const { navigation: { order }, identity: { STYRIMP } } = require("../../tools/console-reference.json")
  const groups = roles => navigation.buildNavigation({ variant: "admin", roles }).map(group => group.label ?? group.items[0].label)
  assert.deepEqual(groups(["Partner.Admin"]), order.map(label => label.replace("{section}", STYRIMP.section)))
  assert.deepEqual(groups(["Partner.DeviceOperator"]), ["Overview", "Services", "Operations"])
})

test("partner pages never request the full customer inventory or use global pricing for a single customer", () => {
  const pages = new URL("../app/(admin)/msp/", import.meta.url)
  for (const path of fs.readdirSync(pages, { recursive: true }).filter(path => path.endsWith("page.tsx"))) {
    const source = fs.readFileSync(new URL(path, pages), "utf8")
    assert.doesNotMatch(source, /["'`]\/api\/admin\/customers["'`]/, path)
    if (path !== "settings/pricing/page.tsx") assert.doesNotMatch(source, /billing \+ "\/customers"/, path)
  }
  assert.doesNotMatch(fs.readFileSync(new URL("../lib/partner-scope.ts", import.meta.url), "utf8"), /"\/api\/admin\/customers"/)
  assert.doesNotMatch(fs.readFileSync(new URL("../components/AdminLicensesPage.tsx", import.meta.url), "utf8"), /\("\/customers"\)/)
})

test("the bell shows installation expiry only to exact partner administrators", () => {
  const options = { preview: true, attention: { items: [] }, previewClientSecrets: {
    credentials: [{ key: "AZURE_AD_CLIENT_SECRET", source: "environment", expired: true }],
  } }
  assert.match(shell(["Partner.Admin"], options), /STYRIMP - MSP client secret has expired/)
  for (const roles of [["partner.admin"], ["Partner.DeviceOperator"], ["Customer.Admin"]])
    assert.doesNotMatch(shell(roles, options), /STYRIMP - MSP client secret/)
})

test("server page loaders use the authenticated session kind for the same home tenant", async () => {
  let kind = "partner"
  const homeTenantId = "aaaaaaaa-0000-0000-0000-000000000001"
  const partner = "bbbbbbbb-0000-0000-0000-000000000002"
  const me = { customerId: null, homeTenantId, roles: ["Customer.Viewer"] }
  const { loadMe, portalAccess } = load("../lib/internal-api.ts", {
    "./account-method": { accountMethod: (organisation, customer, home) =>
      require("../lib/account-method.ts").accountMethod(organisation, customer, home, partner) },
    "./session-ended": require("../lib/session-ended.ts"), "./roles": require("../lib/roles.ts"),
    "./page-session": { requirePageSession: () => ({ kind, user: me }) },
    "next/headers": { headers: () => new Headers() }, "next/navigation": { redirect: assert.fail },
  }, { fetch: async () => Response.json(me) })
  assert.equal((await loadMe()).accountMethod, "Signed in as staff")
  me.customerId = "example"
  assert.equal((await portalAccess()).me.accountMethod, undefined)
  kind = "customer"
  assert.equal((await portalAccess()).me.accountMethod, "Your organisation's account")
})

test("an unconfirmed switch warns both staff roles throughout the console only", () => {
  for (const role of ["Partner.Admin", "Partner.DeviceOperator"]) {
    const me = { roles: [role], staffAppConfirmBy: "2031-01-02T10:30:00Z" }
    for (const active of ["settings", "devices", "overview"]) {
      const html = shell(me.roles, { me, active })
      assert.match(html, /new staff app needs confirmation.*11:30.*previous app/)
      assert.ok(html.indexOf("needs confirmation") < html.indexOf("data-page-content"))
    }
    assert.doesNotMatch(shell(me.roles, { me, variant: "customer" }), /needs confirmation/)
    assert.doesNotMatch(shell(me.roles), /needs confirmation/)
  }
})

test("only exact partner administrators can read recurring sales through the billing proxy", async () => {
  let role = ""
  let calls = 0
  const proxy = load("../app/api/v1/admin/billing/[...action]/route.ts", {
    "next/server": { NextResponse: Response }, "@/lib/client-secrets/access.mjs": access,
    "@/lib/auth": { safeAuth: () => role ? { user: { roles: [role] } } : null },
    "@/lib/server-api": { proxyToPlatformApi: (_, path) => {
      assert.equal(path, "/api/v1/admin/billing/recurring-sales")
      calls++
      return new Response()
    } },
  })
  const send = method => proxy[method]({ method, nextUrl: { search: "" } }, { params: Promise.resolve({ action: ["recurring-sales"] }) })
  assert.equal((await send("GET")).status, 401)
  for (role of ["Customer.Admin", "Customer.BillingReader", "Partner.DeviceOperator", "partner.admin"])
    assert.equal((await send("GET")).status, 403)
  role = "Partner.Admin"
  for (const method of ["POST", "PUT"]) assert.equal((await send(method)).status, 405)
  assert.equal(calls, 0)
  const response = await send("GET")
  assert.equal(response.status, 200)
  assert.equal(response.headers.get("cache-control"), "no-store")
  assert.equal(calls, 1)
})

test("the recurring sales tab is admin-only and distinguishes empty, incomplete and failed reports", () => {
  const billing = require("../lib/billing.ts")
  const { BillingTabs } = load("../components/billing/AzureUsage.tsx", {
    "next/navigation": { useSearchParams: () => new URLSearchParams("customerId=chosen") },
    "@/components/ui/button": {}, "@/lib/server-clock": {}, "@/lib/billing": billing,
    "@/lib/navigation": navigation, "@/lib/source": require("../lib/source.ts"), "@/lib/azure-sync": require("../lib/azure-sync.ts"),
    "../azure/Costs.module.css": {},
  }, { URLSearchParams })
  const portal = renderToStaticMarkup(createElement(BillingTabs, { admin: false, access: { licenseBilling: true, azureBilling: true, invoices: true } }))
  assert.doesNotMatch(portal, /recurring-sales|Recurring sales/)
  const { sampleSales } = require("../components/preview/recurring-sales.ts")
  const page = load("../components/billing/RecurringSalesPage.tsx", {
    "./AzureUsage": { BillingTabs }, "@/lib/billing": billing, "@/lib/recurring-sales": require("../lib/recurring-sales.ts"),
    "@/lib/inventory-table": require("../lib/inventory-table.ts"), "@/components/ui/button": { Button: "button" },
    "@/components/AlertProvider": { ConsoleUserId: require("react").createContext("example") },
    "@/components/inventory/InventoryTable": { InventoryTable: props => createElement("div", null,
      props.localExport(props.rows, props.defaults.keys), props.details(props.rows[0]), props.actions(props.rows[0])) },
  }).default
  const render = report => renderToStaticMarkup(createElement(page, { report }))
  assert.match(render(null), /role="alert".*could not be loaded/)
  assert.match(render(sampleSales([])), /No active customers with licenses/)
  const html = render(sampleSales([{ id: "a&b", name: "Example" }]))
  assert.match(html, /tab=recurring-sales" aria-current="page"/)
  assert.match(html, /Incomplete estimate.*1 subscription has no selling price/)
  assert.match(html, /Annual · EUR.*Monthly · EUR/)
  assert.match(html, /1 of 1 stored subscriptions priced<.*1 of 2 stored subscriptions priced · Incomplete/)
  const outdated = render(sampleSales([{ id: "a", name: "Example" }], "failed"))
  assert.match(outdated, /1 of 1 stored subscriptions priced · Incomplete/)
  assert.doesNotMatch(html, /not included/)
  assert.match(render(sampleSales([{ id: "a", name: "Example" }], "not-included")), /3 active customers are not included/)
  assert.match(render(sampleSales([], "not-included")), /No active customers with licenses.*3 active customers are not included/)
  assert.match(html, /Export CSV · 2 matching rows/)
  assert.match(html, /href="\?tab=licenses&amp;customerId=a%26b"/)
})
