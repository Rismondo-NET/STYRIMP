import assert from "node:assert/strict"
import test from "node:test"
import { buildOverview } from "./overview.ts"
import { storedAttention } from "./overview-attention.ts"
import { buildLinks } from "./navigation.ts"

const links = { licenses: "/l", subscriptions: "/s", orders: "/o", devices: "/d", registerDevice: "/r" }
const device = (id, extra = {}) => ({ id, serialNumber: id, hardwareHashPresent: true, productKeyPresent: false, manufacturer: "OEM", model: "M", deviceGroupId: "g", deviceGroupName: "Office", uploadedDate: "2026-09-01T10:00:00Z", ...extra })
const inventory = (items, extra = {}) => ({ data: { items, totalCount: items.length, hasMore: false, message: null, ...extra }, error: null })
const subscription = (id, extra = {}) => ({ id, partnerCenterSubscriptionId: id, friendlyName: `Product ${id}`, quantity: 10, status: "active", isAzurePlan: false, ...extra })
const request = (id, extra = {}) => ({ id, actionType: "buy", status: "blocked_provider_writes_disabled", requestedQuantity: 5, targetSkuId: "SKU", createdAt: "2026-09-02T10:00:00Z", updatedAt: "2026-09-02T11:00:00Z", ...extra })
const loaded = (data) => ({ data, error: null })
const synced = { licensesSyncEnabled: true, licensesLastSyncSuccessAt: "2026-09-01T08:00:00Z", licensesLastSyncStatus: "success" }
const failed = { data: null, error: "Not available" }
const build = (extra = {}) => buildOverview({ audience: "customer", readAt: "2026-09-01T10:00:00Z", licensesEnabled: true, azureEnabled: extra.licensesEnabled !== false, canRequest: true, canOrder: true, canRegisterDevices: true, devices: inventory([device("1")]), subscriptions: loaded([subscription("a")]), requests: loaded([]), licenseSync: synced, links, ...extra })
const cell = (overview, topic) => overview.standing.find((item) => item.topic === topic)

test("a complete, quiet customer is in order and needs nobody", () => {
  const overview = build()
  assert.deepEqual(overview.attention, [])
  assert.equal(cell(overview, "Licenses").headline, "10 seats")
  assert.equal(cell(overview, "Autopilot").headline, "1 registered device")
  assert.equal(cell(overview, "Orders").headline, "None open")
  assert.ok(["Licenses", "Autopilot", "Orders"].every((topic) => cell(overview, topic).state === "ok"))
})

test("data that failed to load is never shown as zero or in order", () => {
  const overview = build({ devices: failed, subscriptions: failed, requests: failed })
  for (const item of overview.standing) {
    assert.equal(item.headline, "Unavailable")
    assert.equal(item.state, "error")
  }
  assert.equal(overview.attention.length, 3)
  assert.deepEqual([overview.services, overview.activity], [[], []])
})

test("incomplete or saved inventory says so and claims no total", () => {
  for (const devices of [inventory([device("1")], { totalCount: 90, unavailableDeviceGroups: [{ deviceGroupId: "g" }] }), inventory([device("1", { snapshotSyncedAt: "2026-09-01T08:00:00Z" })]), { ...inventory([device("1")], { totalCount: 90 }), error: "stopped" }]) {
    const overview = build({ devices })
    assert.equal(cell(overview, "Autopilot").headline, "1 device loaded")
    assert.equal(cell(overview, "Autopilot").state, "attention")
    assert.equal(overview.attention.length, 1)
  }
})

test("the Azure Plan is reported without inventing a number of subscriptions", () => {
  const plan = subscription("p", { friendlyName: "Azure Plan", isAzurePlan: true, quantity: 1 })
  const overview = build({ subscriptions: loaded([subscription("a"), plan, subscription("d", { friendlyName: "Azure Active Directory Premium P1", quantity: 5 })]) })
  assert.equal(cell(overview, "Licenses").headline, "15 seats")
  assert.equal(cell(overview, "Azure").headline, "Azure Plan active")
  assert.equal(cell(overview, "Azure").proof, "View subscriptions")
  assert.deepEqual(overview.services.map((item) => item.amount), ["10 seats", "5 seats", "Active"])
  assert.equal(cell(build(), "Azure").headline, "No Azure Plan")
  const usage = build({ subscriptions: loaded([subscription("a"), subscription("s", { friendlyName: "Azure subscription • Sandbox", quantity: 1 })]) })
  assert.equal(cell(usage, "Licenses").headline, "10 seats")
  assert.deepEqual(usage.services.map((item) => item.amount), ["10 seats", "Active"])
  assert.equal(cell(build({ subscriptions: loaded([{ ...plan, status: "suspended" }]) }), "Azure").state, "attention")
})

test("unknown seat counts are never shown as zero or in order", () => {
  const unknown = subscription("n", { quantity: null })
  const none = cell(build({ subscriptions: loaded([unknown]) }), "Licenses")
  assert.equal(none.headline, "Seats unavailable")
  assert.equal(none.state, "neutral")
  const mixed = cell(build({ subscriptions: loaded([subscription("a"), unknown, subscription("x", { status: "suspended" })]) }), "Licenses")
  assert.equal(mixed.headline, "At least 10 seats")
  assert.equal(mixed.proof, "in 2 active subscriptions, 1 suspended, 1 without a seat count")
})

test("licenses that were never synced are not reported as zero", () => {
  const overview = build({ subscriptions: loaded([]), licenseSync: { licensesSyncEnabled: true } })
  for (const topic of ["Licenses", "Azure"]) {
    assert.equal(cell(overview, topic).headline, "Not synced yet")
    assert.equal(cell(overview, topic).state, "neutral")
  }
  assert.equal(overview.licensesAsOf, null)
  assert.equal(overview.servicesEmpty, "Subscriptions have not been synced yet.")
  assert.equal(cell(build({ subscriptions: loaded([]) }), "Licenses").headline, "0 seats")
})

test("saved figures are dated and lose their green state when sync is off or failed", () => {
  const off = build({ licenseSync: { ...synced, licensesSyncEnabled: false, licensesLastSyncStatus: "disabled" } })
  assert.equal(cell(off, "Licenses").headline, "10 seats")
  assert.equal(cell(off, "Licenses").state, "neutral")
  assert.match(off.attention[0].text, /last synced on 01\.09\.2026, 10:00/)
  assert.equal(cell(build({ licenseSync: { ...synced, licensesLastSyncStatus: "failed" } }), "Licenses").state, "neutral")
  assert.match(build().licensesAsOf, /2026/)
})

test("an empty inventory that the server explains is complete", () => {
  const overview = build({ devices: inventory([], { message: "No Partner Center-visible Autopilot devices were returned." }) })
  assert.deepEqual(overview.attention, [])
  assert.equal(cell(overview, "Autopilot").proof, "No devices yet")
  assert.equal(overview.activityEmpty, "No orders or device registrations yet.")
})

test("missing activity is not described as no activity", () => {
  assert.equal(build({ devices: failed, requests: failed }).activityEmpty, "Recent activity could not be loaded.")
  assert.match(build({ devices: failed }).activityEmpty, /^Some activity could not be loaded/)
  assert.equal(build({ licensesEnabled: false, devices: failed }).activityEmpty, "Recent activity could not be loaded.")
})

test("unknown module access is not described as a disabled module", () => {
  const overview = build({ licensesEnabled: false, moduleError: "Not available" })
  assert.equal(cell(overview, "Licenses").headline, "Unavailable")
  assert.match(overview.servicesEmpty, /could not be loaded/)
})

test("a disabled Autopilot module asks for nothing and offers nothing", () => {
  const overview = build({ autopilotEnabled: false, devices: { data: null, error: null } })
  assert.equal(cell(overview, "Autopilot").headline, "Not enabled")
  assert.equal(cell(overview, "Autopilot").href, undefined)
  assert.deepEqual(overview.attention, [])
  assert.deepEqual(overview.actions.map((item) => item.label), ["Order licenses"])
})

test("activity names the product that was requested from the live catalogue", () => {
  const text = (extra) => build({ requests: loaded([request("1", extra)]), devices: inventory([]) }).activity[0].text
  assert.match(text({ targetOfferId: "CFQ7TTC0LH18:0001:CFQ7TTC0ABCD", targetSkuId: "0001" }), /Microsoft 365 Business Basic/)
  assert.match(text({ targetOfferId: "CFQ7TTC0LFLZ", targetSkuId: "CFQ7TTC0LFLZ" }), /Microsoft 365 E5/)
  assert.match(text({ targetOfferId: "CFQ7TTC0LH18", targetSkuId: "MICROSOFT_365_BUSINESS_PREMIUM" }), /Microsoft 365 Business Premium/)
})

test("recorded orders are open but never described as placed with Microsoft", () => {
  const overview = build({ requests: loaded([request("1"), request("2", { status: "pending_approval" }), request("3", { status: "failed" })]) })
  assert.equal(cell(overview, "Orders").headline, "2 open")
  assert.equal(cell(overview, "Orders").proof, "2 waiting for approval")
  assert.equal(cell(build({ requests: loaded([request("1")]) }), "Orders").proof, "1 waiting for approval")
  const texts = overview.activity.map((item) => item.text)
  assert.ok(texts.filter((text) => text.endsWith("is waiting for approval")).length === 2 && texts.some((text) => text.endsWith("failed")))
  assert.ok(texts.every((text) => !/deliver|purchas|placed/i.test(text)))
})

test("one upload is one activity, newest first, and unknown dates are left out", () => {
  const overview = build({ devices: inventory([device("1"), device("2"), device("3", { uploadedDate: "2026-09-03T10:00:00Z" }), device("4", { uploadedDate: null }), device("5", { uploadedDate: "bad" })]) })
  assert.deepEqual(overview.activity.map((item) => item.text), ["Device 3 was added to Office", "2 devices were added to Office"])
})

test("a disabled module, a viewer and a missing capability remove the matching actions", () => {
  assert.deepEqual(build({ licensesEnabled: false }).actions.map((item) => item.label), ["Register Autopilot device"])
  assert.equal(cell(build({ licensesEnabled: false }), "Orders").headline, "Not enabled")
  assert.deepEqual(build({ canRequest: false, canOrder: false }).actions, [])
  assert.deepEqual(build({ canRegisterDevices: false }).actions.map((item) => item.label), ["Order licenses"])
})

test("a suspended customer and a failed sync need attention", () => {
  assert.match(build({ customerStatus: "suspended" }).attention[0].text, /This customer is suspended/)
  assert.match(build({ licenseSync: { ...synced, licensesLastSyncStatus: "failed" } }).attention[0].text, /last synced on/)
})

test("figures are only in order after a sync that is known to have worked", () => {
  for (const licensesLastSyncStatus of [undefined, null, "running"]) {
    assert.equal(cell(build({ licenseSync: { ...synced, licensesLastSyncStatus } }), "Licenses").state, "neutral")
  }
})

test("subscriptions Microsoft no longer returns are not counted", () => {
  const overview = build({ subscriptions: loaded([subscription("a"), { ...subscription("gone"), status: "not_returned" }]) })
  assert.match(cell(overview, "Licenses").proof, /1 active subscription/)
  assert.equal(overview.services.length, 1)
})

test("a view-only customer is offered devices but no orders", () => {
  assert.deepEqual(build({ canOrder: false }).actions.map((item) => item.label), ["Register Autopilot device"])
})

const scope = { variant: "admin", roles: ["Partner.Admin"], customerId: "c1" }
const storedRow = {
  id: "c1", name: "Example", status: "active",
  licenses: { ...synced, hasSubscriptions: true, suspended: 1, waiting: 1 },
  devices: { unidentified: 0, syncedAt: synced.licensesLastSyncSuccessAt },
}
const data = { readAt: "2026-09-01T10:00:00Z", customers: [storedRow] }

test("Overview and stored attention agree on conditions, urgency and scoped destinations", () => {
  const overview = build({
    links: buildLinks(scope), requests: loaded([request("1", { status: "pending_approval" })]),
    subscriptions: loaded([subscription("s", { status: "suspended" })]),
  })
  const snapshot = storedAttention(data, scope)
  const destination = item => [item.state, item.href, item.action]
  assert.deepEqual(snapshot.items.map(destination), overview.attention.map(destination))
  assert.equal(snapshot.items.length, 2)
  assert.ok(snapshot.items.every(item => item.href.includes("customerId=c1")))
  assert.match(snapshot.items[1].href, /tab=subscriptions&status=suspended/)
  assert.equal(snapshot.readAt, data.readAt)
})

test("a missing or mismatched customer can never fall back to the partner summary", () => {
  assert.throws(() => storedAttention(data, { ...scope, customerId: "c2" }))
  assert.throws(() => storedAttention(data, { variant: "customer", roles: [] }))
  assert.throws(() => storedAttention({ ...data, customers: [] }, scope))
  assert.throws(() => storedAttention({ ...data, customers: [{ ...storedRow, licenses: undefined }] }, scope))
  assert.throws(() => storedAttention({ ...data, customers: [{ ...storedRow, licenses: { suspended: 0, waiting: 0 } }] }, scope))
  const own = storedAttention(data, { ...scope, variant: "customer", roles: ["Customer.Viewer"] })
  assert.ok(own.items.every(item => (item.href === "/orders" || item.href.startsWith("/licenses?")) && !item.href.includes("customerId")))
})

test("a partial read keeps available work, and missing inventory is not an all-clear", () => {
  const partial = { ...storedRow, licenses: { ...storedRow.licenses, suspended: null }, devices: { unidentified: 0, syncedAt: null } }
  const snapshot = storedAttention({ ...data, customers: [partial] }, scope)
  assert.equal(snapshot.missingInventory, true)
  assert.equal(snapshot.items.length, 2)
  assert.ok(snapshot.items.some(item => item.state === "error"))
  assert.ok(snapshot.items.some(item => item.action === "Review requests"))
})

test("partner summary names each affected customer and omits disabled modules", () => {
  const other = { ...storedRow, id: "other", name: "Other", status: "suspended", licenses: null, devices: null }
  const snapshot = storedAttention({ ...data, customers: [storedRow, other] }, { ...scope, customerId: undefined })
  assert.deepEqual(snapshot.items.map(item => item.customer), ["Example", "Example", "Other"])
  assert.equal(snapshot.items.at(-1).href, "/msp/customer?customerId=other")
})

test("one platform update alert belongs only to the partner console, on Overview and in the alert panel", () => {
  const alert = { id: "update:1.2.3", text: "STYRIMP 1.2.3 is available.", state: "attention", href: "/msp/settings/updates", action: "Review update" }
  assert.deepEqual(build({ audience: "partner", updateVersion: "1.2.3", links: buildLinks(scope) }).attention, [alert])
  const update = { ...data, updateVersion: "1.2.3" }
  assert.deepEqual(storedAttention(update, scope).items.at(-1), alert)
  assert.equal(storedAttention(update, { ...scope, variant: "customer", roles: ["Customer.Viewer"] }).items.length, 2)
  assert.deepEqual(build({ updateVersion: "1.2.3" }).attention, [])
})

test("only partner admins see approved work to order, including for a view-only customer", () => {
  const requests = loaded([request("old"), request("new", { status: "approved" }), request("done", { status: "executed" })])
  const partner = build({ requests, audience: "partner", partnerAdmin: true, canOrder: false, links: buildLinks(scope) })
  assert.equal(cell(partner, "Orders").proof, "1 waiting for approval, 1 approved")
  assert.equal(cell(partner, "Orders").headline, "2 open")
  const stored = { ...data, customers: [{ ...storedRow, licenses: { ...storedRow.licenses, suspended: 0, toOrder: 1 } }] }
  assert.deepEqual(storedAttention(stored, scope).items.map(x => x.text), partner.attention.map(x => x.text))
  assert.equal(partner.attention[1].href, "/msp/orders?customerId=c1")
  assert.deepEqual(storedAttention(stored, { ...scope, roles: ["Partner.DeviceOperator"] }).items, [])
  assert.equal(build({ requests }).attention.length, 1)
  const operator = build({ requests, audience: "partner", views: { licenses: false, devices: true } })
  assert.deepEqual(operator.attention, [])
  assert.deepEqual(operator.standing.map(item => item.topic), ["Autopilot"])
})

test("Azure-only customers see their request count and a working Azure destination", () => {
  const customer = { variant: "customer", customerId: "c1", roles: ["Customer.Admin"] }
  const page = build({ requests: loaded([request("id", { actionType: "azure_plan_create" })]), licensesEnabled: false, azureEnabled: true, links: buildLinks(customer) })
  assert.equal(cell(page, "Orders").headline, "1 open")
  assert.equal(page.attention[0].href, "/orders")
  const stored = { ...data, customers: [{ ...storedRow, licenses: null, azureRequests: { waiting: 1 } }] }
  assert.equal(storedAttention(stored, customer).items[0].href, "/orders")
})

test("a customer role sees only its own areas, without a hint that something is turned off", () => {
  const topics = (overview) => overview.standing.map((item) => item.topic)
  const operator = build({ licensesEnabled: false, canOrder: false, views: { licenses: false, devices: true } })
  assert.deepEqual(topics(operator), ["Autopilot"])
  assert.deepEqual(operator.show, { services: false, activity: true })
  const manager = build({ autopilotEnabled: false, canRequest: false, views: { licenses: true, devices: false } })
  assert.deepEqual(topics(manager), ["Licenses", "Azure", "Orders"])
  const billing = build({ licensesEnabled: false, autopilotEnabled: false, billingEnabled: true, canOrder: false, canRequest: false, views: { licenses: false, devices: false } })
  assert.deepEqual(topics(billing), ["Billing"])
  const invoices = build({ billingEnabled: true, invoices: true, views: { licenses: false, devices: false } })
  assert.equal(invoices.standing[0].proof, "Invoices and open balances")
  assert.equal(billing.standing[0].proof, "Estimated recurring charges")
  assert.deepEqual(billing.show, { services: false, activity: false })
  // Reading the modules failed, so Autopilot is unknown. The role still decides.
  const unknown = build({ licensesEnabled: false, autopilotEnabled: undefined, moduleError: "Not available", canOrder: false, canRequest: false, views: { licenses: false, devices: false } })
  assert.deepEqual(unknown.standing.map((item) => [item.topic, item.headline]), [["Billing", "Unavailable"]])
  assert.equal(unknown.attention.length, 1)
  const off = build({ licensesEnabled: false, autopilotEnabled: false, canOrder: false, canRequest: false, views: { licenses: false, devices: false } })
  assert.deepEqual(off.standing.map((item) => [item.topic, item.headline, item.proof]), [["Billing", "Not enabled", "Ask your partner"]])
  for (const overview of [operator, manager, billing]) assert.doesNotMatch(JSON.stringify(overview.standing), /Not enabled/)
})

test("partner Orders include license and Azure work independently of portal switches", () => {
  const requests = loaded([request("license"), request("azure", { status: "approved", actionType: "azure_plan_create" })])
  for (const azureEnabled of [true, false]) {
    const input = { licensesEnabled: false, azureEnabled, requests, links: buildLinks(scope) }
    const overview = build({ ...input, audience: "partner", partnerAdmin: true })
    assert.equal(cell(overview, "Orders").proof, "1 waiting for approval, 1 approved")
    assert.equal(overview.attention.length, 2)
    assert.equal(overview.attention.every(item => item.href === input.links.orders), true)
    assert.equal(overview.activity.filter(item => item.id === "license" || item.id === "azure").length, 2)
    const noRole = build({ ...input, views: { licenses: false, devices: true } })
    assert.deepEqual(noRole.attention, [])
    assert.equal(noRole.activity.some(item => item.id === "license" || item.id === "azure"), false)
    if (!azureEnabled) assert.deepEqual(build(input).attention, [])
  }
})

test("stale sync alerts use the read time, strict 6-hour boundary and Auto-sync switch", () => {
  const readAt = "2026-09-01T14:00:01Z"
  assert.deepEqual(build({ readAt: "2026-09-01T14:00:00Z" }).attention, [])
  const stale = build({ readAt })
  assert.notEqual(cell(stale, "Licenses").state, "ok")
  assert.equal(stale.attention[0].text, "Licenses were last synced on 01.09.2026, 10:00. The figures can be out of date.")
  // Only a partner administrator can start the sync, and gets the way to it.
  const partner = storedAttention({ ...data, readAt }, scope).items.at(-1)
  assert.match(partner.text, /No automatic sync has succeeded since\. Sync now, or check background jobs in Settings\.$/)
  assert.equal(partner.href, "/msp/customer?customerId=c1#sync")
  assert.equal(storedAttention({ ...data, readAt }, { ...scope, variant: "customer" }).items.at(-1).text, stale.attention[0].text)
  const off = { ...storedRow, licenses: { ...storedRow.licenses, licensesSyncEnabled: false } }
  assert.match(storedAttention({ ...data, readAt, customers: [off] }, scope).items.at(-1).text, /automatic sync is turned off/)
})

test("a paused license sync raises no alert that nobody can clear, in the bell and on Overview", () => {
  const readAt = "2026-09-02T05:00:00Z"
  const alerts = items => items.filter(item => /sync:/.test(item.id))
  const bell = (licenses, viewer = scope) => alerts(storedAttention({ ...data, readAt, customers: [{ ...storedRow, licenses: { ...storedRow.licenses, ...licenses } }] }, viewer).items)
  const page = extra => alerts(build({ audience: "partner", partnerAdmin: true, readAt, ...extra }).attention)
  for (const change of [{}, { licensesLastSyncStatus: "failed" }, { licensesSyncEnabled: false }]) {
    const licenseSync = { ...synced, ...change }
    assert.equal(bell({ ...change, syncPaused: false }).length, 1)
    assert.equal(bell(change).length, 1, "an older API keeps its alerts")
    assert.deepEqual(bell({ ...change, syncPaused: true }), [])
    assert.deepEqual(alerts(storedAttention({ ...data, readAt, customers: [{ ...storedRow, status: "suspended", licenses: { ...storedRow.licenses, ...change } }] }, scope).items), [])
    assert.equal(page({ licenseSync })[0].text, bell({ ...change, syncPaused: false })[0].text)
    assert.deepEqual(page({ licenseSync, licensesEnabled: false }), [])
    assert.deepEqual(page({ licenseSync, customerStatus: "suspended" }), [])
    assert.equal(page({ licenseSync, licensesEnabled: false, moduleError: "Unavailable" }).length, 1)
  }
  // Other alerts of the same customer stay, and the next good sync ends the alert under its own key.
  assert.ok(storedAttention({ ...data, readAt, customers: [{ ...storedRow, licenses: { ...storedRow.licenses, syncPaused: true } }] }, scope).items.length)
  assert.deepEqual(bell({ licensesLastSyncSuccessAt: "2026-09-02T04:30:00Z" }), [])
  assert.notEqual(cell(build({ audience: "partner", licenseSync: synced, licensesEnabled: false }), "Licenses").state, "ok")
})

test("an inactive customer shows no request alert the API would refuse", () => {
  const refused = { data: null, error: "Requests could not be loaded." }
  const overview = build({ customerStatus: "suspended", requests: refused })
  assert.ok(!overview.attention.some((item) => /request/i.test(item.text)))
  assert.equal(overview.standing.find((item) => item.topic === "Orders").proof, "This customer is not active")
  assert.ok(build({ customerStatus: "active", requests: refused }).attention.some((item) => /request/i.test(item.text)))
})

test("only staff see differing completions and can open them in Orders", () => {
  const requests = loaded([request("check", { status: "executed", verification: { state: "differs" } })])
  assert.deepEqual(build({ requests }).attention, [])
  const [alert] = build({ requests, audience: "partner", partnerAdmin: true }).attention
  assert.match(alert.text, /1 completed request differed .*Check time unknown/)
  assert.equal(alert.href, "/o?status=executed&requestId=check")
})

test("live and stored renewal alerts use the same subscription IDs and scope the filtered link", () => {
  const role = { variant: "admin", roles: ["Partner.Admin"], customerId: "fiction" }
  const dated = { termEnd: "2026-10-01", termDuration: "P1Y", autoRenewEnabled: true }
  const subscriptions = loaded([subscription("b", dated), subscription("a", dated),
    subscription("c", { ...dated, autoRenewEnabled: false }), subscription("monthly", { ...dated, termDuration: "P1M" })])
  const live = build({ subscriptions, links: buildLinks(role) }).attention
  assert.deepEqual(live.map(x => x.text), ["1 subscription is due within 30 days with auto-renew off. Check what happens at term end.", "2 subscriptions are due within 30 days with auto-renew on."])
  const stored = storedAttention({ readAt: "2026-09-01T10:00:00Z", customers: [{ id: "fiction", name: "Example", status: "active",
    licenses: { ...synced, hasSubscriptions: true, suspended: 0, waiting: 0, endingKeys: ["c:2026-10-01"], renewingKeys: ["a:2026-10-01", "b:2026-10-01"] }, devices: null }] }, role)
  assert.deepEqual(stored.items.map(x => x.id), live.map(x => "fiction:" + x.id))
  assert.match(stored.items[0].href, /customerId=fiction&tab=subscriptions&renewal=ending/)
  assert.match(stored.items[1].href, /customerId=fiction&tab=subscriptions&renewal=renewing/)
  assert.notEqual(build({ subscriptions: loaded([subscription("a", dated), subscription("d", dated)]) }).attention[0].id, live[1].id)
  assert.deepEqual(build({ subscriptions, licensesEnabled: false }).attention, [])
  const nextYear = build({ readAt: "2027-09-01T10:00:00Z", licenseSync: { ...synced, licensesLastSyncSuccessAt: "2027-09-01T08:00:00Z" }, links: buildLinks(role),
    subscriptions: loaded(["a", "b"].map(id => subscription(id, { ...dated, termEnd: "2027-10-01" }))) }).attention
  const renewing = nextYear.find(x => x.id.startsWith("renewing:"))
  assert.equal(renewing.text, live[1].text)
  assert.notEqual(renewing.id, live[1].id)
})

test("stored devices age after 48 hours and an unknown inventory never claims zero", () => {
  const devices = inventory([], { syncedAt: "2026-09-01T10:00:00Z" })
  const alerts = readAt => build({ devices, readAt }).attention.filter(item => item.id.startsWith("devices-old:"))
  assert.equal(alerts("2026-09-03T10:00:00Z").length, 0)
  assert.equal(alerts("2026-09-03T10:00:01Z").length, 1)
  const stored = automatic => storedAttention({ ...data, readAt: "2026-09-05T10:00:00Z",
    customers: [{ ...storedRow, devices: { unidentified: 0, syncedAt: "2026-09-01T10:00:00Z", automatic } }] }, scope).items.filter(item => item.id.includes("devices-old:"))
  assert.equal(stored(true).length, 1)
  assert.equal(stored(false).length, 0)
  assert.equal(cell(build({ devices: inventory([], { syncedAt: null }) }), "Autopilot").headline, "Unavailable")
})

test("Azure off hides even previously loaded plans, alerts and request activity", () => {
  const overview = build({ azureEnabled: false, disabledModules: ["azure"], moduleSettings: "/settings/modules",
    subscriptions: loaded([subscription("plan", { isAzurePlan: true }), subscription("hidden", { isAzurePlan: true, status: "suspended" })]),
    requests: loaded([request("plan", { actionType: "azure_plan_create" }), request("change", { actionType: "cancel", azureSubscription: true })]) })
  assert.equal(cell(overview, "Azure").headline, "Not enabled")
  assert.equal(cell(overview, "Azure").href, "/settings/modules")
  assert.equal(cell(overview, "Orders").headline, "None open")
  assert.deepEqual(overview.services, [])
  assert.deepEqual(overview.attention, [])
  assert.ok(!overview.activity.some(item => ["plan", "change"].includes(item.id)))
})

test("only a module still permitted by the partner can be restored locally", () => {
  const input = { licensesEnabled: false, azureEnabled: false, disabledModules: ["azure"] }
  const viewer = build(input)
  assert.equal(cell(viewer, "Licenses").proof, "Ask your partner")
  for (const topic of ["Azure", "Orders"]) assert.equal(cell(viewer, topic).proof, "Ask your organisation’s administrator")
  const admin = build({ ...input, moduleSettings: "/settings" })
  assert.equal(cell(admin, "Azure").href, "/settings")
  assert.equal(cell(admin, "Licenses").href, undefined)
  assert.equal(cell(admin, "Licenses").proof, "Ask your partner")
})

test("first sync is offered only for permitted services and existing partner data stays visible", () => {
  const input = { audience: "partner", licensesEnabled: false, azureEnabled: false, licenseSync: null }
  const empty = build({ ...input, subscriptions: loaded([]) })
  for (const topic of ["Licenses", "Azure"]) assert.equal(cell(empty, topic).headline, "Not enabled")
  assert.doesNotMatch(JSON.stringify(empty), /run the first sync/)
  assert.equal(cell(build(input), "Licenses").headline, "10 seats")
})
