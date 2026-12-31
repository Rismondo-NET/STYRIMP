import assert from "node:assert/strict"
import test from "node:test"
import { COMMAND_GROUPS, buildCommands, buildLinks, buildNavigation, filterCommands, legacyOrdersHref, deviceCapabilitiesPath, withoutDeviceChanges } from "./navigation.ts"

const items = (input) => buildNavigation(input).flatMap((group) => group.items)
const target = ({ label, hint, href }) => ({ label, hint, href })
const linked = (input) => items(input).filter((item) => item.href).map((item) => item.key)

test("each role gets only the pages it can open", () => {
  assert.deepEqual(linked({ variant: "admin", roles: ["Partner.Admin"] }), ["overview", "licenses", "azure", "devices", "orders", "changes", "activity", "customers", "billing", "settings"])
  assert.deepEqual(linked({ variant: "admin", roles: ["Partner.DeviceOperator"] }), ["overview", "devices", "activity"])
  assert.deepEqual(linked({ variant: "customer", roles: ["Customer.Viewer"], licensesEnabled: true }), ["overview", "licenses", "devices", "orders", "activity"])
  assert.deepEqual(linked({ variant: "customer", roles: ["Customer.Viewer"], licensesEnabled: false, autopilotEnabled: true }), ["overview", "devices", "activity"])
  assert.ok(items({ variant: "customer", roles: ["Partner.Admin"], licensesEnabled: true }).every((item) => !item.href?.startsWith("/msp")))
})

test("the preview shows the same pages as the console and never leaves it", () => {
  for (const input of [
    { variant: "admin", roles: ["Partner.Admin"] }, { variant: "admin", roles: ["Partner.DeviceOperator"] },
    { variant: "customer", roles: ["Customer.Admin"], licensesEnabled: true, azureEnabled: true, billingEnabled: true },
    { variant: "customer", roles: ["Customer.BillingReader"], billingEnabled: true },
  ]) {
    assert.deepEqual(linked({ ...input, preview: true }), linked(input))
    for (const item of items({ ...input, preview: true })) assert.match(item.href, /^\/preview\//)
  }
})

test("a customer role outside Devices gets no device link, even when module access could not be read", () => {
  for (const role of ["Customer.LicenseManager", "Customer.BillingReader"]) assert.ok(!linked({ variant: "customer", roles: [role] }).includes("devices"), role)
  assert.deepEqual(linked({ variant: "customer", roles: ["Customer.BillingReader"], billingEnabled: true }), ["overview", "billing"])
  for (const role of ["Customer.Viewer", "Customer.DeviceOperator", "Customer.Admin"]) assert.ok(linked({ variant: "customer", roles: [role] }).includes("devices"), role)
})

test("a customer sees Billing only when it is turned on for them", () => {
  const viewer = { variant: "customer", roles: ["Customer.Viewer"], licensesEnabled: true }
  assert.ok(!linked(viewer).includes("billing"))
  assert.ok(!linked({ ...viewer, billingEnabled: false }).includes("billing"))
  assert.equal(items({ ...viewer, billingEnabled: true }).find((item) => item.key === "billing").href, "/billing")
  assert.ok(items({ variant: "admin", roles: ["Partner.Admin"] }).every((item) => item.href))
})

test("Azure is a read-only page in search and navigation, independently entitled from Licenses", () => {
  const viewer = { variant: "customer", roles: ["Customer.Viewer"], customerId: "other" }
  const azure = (input) => filterCommands(buildCommands(input), "azure")
  assert.deepEqual(azure({ ...viewer, licensesEnabled: true }), [])
  assert.deepEqual(azure({ ...viewer, azureEnabled: false }), [])
  assert.deepEqual(azure({ ...viewer, azureEnabled: true }).map(target), [{ label: "Azure subscriptions", hint: "Page", href: "/azure" }, { label: "Orders", hint: "Page", href: "/orders" }])
  assert.deepEqual(azure({ variant: "admin", roles: ["Partner.DeviceOperator"], customerId: "a&b" }), [])
  assert.deepEqual(azure({ variant: "admin", roles: ["Partner.Admin"], customerId: "a&b" }).map(target).slice(0, 1),
    [{ label: "Azure subscriptions", hint: "Page", href: "/msp/azure?customerId=a%26b" }])
  assert.deepEqual(azure({ ...viewer, variant: "admin" }), [])
})

test("partner links keep the customer that is being worked on", () => {
  const input = { variant: "admin", roles: ["Partner.Admin"], customerId: "a&b" }
  const href = Object.fromEntries(items(input).map((item) => [item.key, item.href]))
  assert.equal(href.licenses, "/msp/licenses?customerId=a%26b")
  assert.equal(href.orders, "/msp/orders?customerId=a%26b")
  assert.equal(href.billing, "/msp/billing?customerId=a%26b")
  assert.equal(href.customers, "/msp/customers?customerId=a%26b")
  assert.equal(href.settings, "/msp/settings?customerId=a%26b")
  assert.equal(items({ variant: "customer", roles: [], licensesEnabled: true, customerId: "other" }).find((item) => item.key === "licenses").href, "/licenses")
})

test("search offers actions only to roles that may request changes, and customers only to partners", () => {
  const labels = (input, customers) => buildCommands(input, customers).map((command) => command.label)
  const customers = [{ id: "1", name: "Contoso" }]
  assert.ok(labels({ variant: "customer", roles: ["Customer.LicenseManager"], licensesEnabled: true, commerceMode: "approval_required" }).includes("Order licenses"))
  assert.ok(!labels({ variant: "customer", roles: ["Customer.LicenseManager"], licensesEnabled: false }).includes("Order licenses"))
  const viewer = labels({ variant: "customer", roles: ["Customer.Viewer"], licensesEnabled: true }, customers)
  for (const label of ["Order licenses", "Register Autopilot device", "Contoso"]) assert.ok(!viewer.includes(label), label)
  assert.deepEqual(filterCommands(buildCommands({ variant: "admin", roles: ["Partner.Admin"] }, customers), " CON ").map((command) => command.href),
    ["/msp/settings/connection-status", "/msp/overview?customerId=1", "/msp/settings/flytimp", "/msp/settings/certificate"])
  assert.deepEqual(filterCommands(buildCommands({ variant: "admin", roles: ["Partner.Admin"], customerId: "1" }), "device register").map((command) => command.href), ["/msp/devices/autopilot?customerId=1&upload=single"])
})

test("partner actions are offered only when a customer is known", () => {
  const actions = (customerId) => buildCommands({ variant: "admin", roles: ["Partner.Admin"], customerId, commerceMode: "self_service" }).filter((command) => command.hint === "Action")
  assert.deepEqual(actions(undefined), [])
  assert.deepEqual(actions(null), [])
  assert.equal(actions("b").length, 2)
  assert.ok(actions("b").every((command) => command.href.includes("customerId=b")))
})

test("a customer without the Autopilot module gets no device links, partner staff keep theirs", () => {
  const customer = { variant: "customer", roles: ["Customer.DeviceOperator"], licensesEnabled: true, autopilotEnabled: false }
  assert.deepEqual(linked({ ...customer, roles: ["Customer.Admin"] }), ["overview", "licenses", "orders", "activity", "settings"])
  assert.deepEqual(buildCommands(customer).filter((command) => command.href.includes("devices")), [])
  assert.ok(linked({ variant: "admin", roles: ["Partner.DeviceOperator"], autopilotEnabled: false }).includes("devices"))
})

test("legacy license links keep the request and customer on Orders, including invalid scopes", () => {
  for (const tab of ["history", " Requests "]) {
    const params = { tab, customerId: "a&b", requestId: "r&2" }
    assert.equal(legacyOrdersHref("admin", params), "/msp/orders?customerId=a%26b&requestId=r%262")
    assert.equal(legacyOrdersHref("customer", { tab, requestId: "r" }), "/orders?requestId=r")
    assert.equal(legacyOrdersHref("admin", { tab, customerId: "" }), "/msp/orders?customerId=")
    assert.equal(legacyOrdersHref("admin", { tab, customerId: ["all", "b"] }), "/msp/orders?customerId=all&customerId=b")
    assert.equal(legacyOrdersHref("customer", { tab, mode: "view_only" }, true), "/preview/customer-orders?mode=view_only")
  }
  assert.equal(legacyOrdersHref("admin", { tab: "subscriptions" }), undefined)
  assert.equal(legacyOrdersHref("admin"), undefined)
  assert.equal(buildLinks({ variant: "admin", roles: [], preview: true, customerId: "all" }).orders, "/preview/admin-orders?customerId=all")
  assert.equal(buildLinks({ variant: "customer", roles: [], customerId: "other" }).orders, "/orders")
})

test("device commands can be left out and each area reads its own capabilities", () => {
  const commands = buildCommands({ variant: "admin", roles: ["Partner.Admin"], customerId: "a", commerceMode: "self_service" })
  assert.ok(commands.some((item) => item.label === "Register Autopilot device"))
  assert.deepEqual(withoutDeviceChanges(commands), commands.filter((item) => item.label !== "Register Autopilot device"))
  assert.equal(deviceCapabilitiesPath({ variant: "admin", customerId: "a/b" }), "/api/v1/admin/customers/a%2Fb/devices/autopilot/capabilities")
  assert.equal(deviceCapabilitiesPath({ variant: "customer", customerId: "a" }), "/api/v1/customers/a/devices/autopilot/capabilities")
  assert.equal(deviceCapabilitiesPath({ variant: "customer", customerId: null }), undefined)
})

test("actions the server would refuse are not offered", () => {
  const roles = ["Customer.Admin"]
  const labels = (extra) => buildCommands({ variant: "customer", roles, licensesEnabled: true, autopilotEnabled: true, commerceMode: "self_service", ...extra }).filter((item) => item.hint === "Action").map((item) => item.label)
  assert.deepEqual(labels({}), ["Order licenses", "Register Autopilot device"])
  assert.deepEqual(labels({ roles: ["Customer.DeviceOperator"] }), ["Register Autopilot device"])
  assert.deepEqual(labels({ roles: ["Customer.LicenseManager"] }), ["Order licenses"])
  assert.deepEqual(labels({ roles: ["Customer.BillingReader"] }), [])
  for (const commerceMode of ["view_only", undefined]) assert.deepEqual(labels({ commerceMode }), ["Register Autopilot device"])
  // Module access could not be read.
  assert.deepEqual(labels({ autopilotEnabled: undefined }), ["Order licenses"])
  assert.deepEqual(buildCommands({ variant: "admin", roles: ["Partner.Admin"], customerId: "a", commerceMode: "view_only" }).filter((item) => item.hint === "Action").map((item) => item.label), ["Register Autopilot device"])
})

test("Activity and its command keep partner scope, and customer links use only the signed-in customer", () => {
  for (const [input, expected] of [
    [{ variant: "admin", roles: ["Partner.Admin"] }, "/msp/activity"],
    [{ variant: "admin", roles: ["Partner.DeviceOperator"], customerId: "a&b" }, "/msp/activity?customerId=a%26b"],
    [{ variant: "customer", roles: ["Customer.Viewer"], autopilotEnabled: false, azureEnabled: true, customerId: "ignored" }, "/activity"],
    [{ variant: "admin", roles: ["Partner.Admin"], preview: true }, "/preview/activity?variant=admin"],
  ]) {
    assert.equal(items(input).find((item) => item.key === "activity").href, expected)
    assert.deepEqual(filterCommands(buildCommands(input), "activity").map(target), [{ label: "Activity", href: expected, hint: "Page" }])
  }
})

test("every search result belongs to a shown group and has an icon", () => {
  const customers = [{ id: "a", name: "Contoso" }]
  const commands = buildCommands({ variant: "admin", roles: ["Partner.Admin"], customerId: "a", commerceMode: "self_service" }, customers)
  const groups = COMMAND_GROUPS.map((group) => group.hint)
  assert.ok(commands.every((command) => command.icon && groups.includes(command.hint)))
  assert.deepEqual(commands.filter((command) => command.hint === "Setting").map((command) => command.label), ["Markup and customers", "Price lists", "Region", "Customer sign-in", "App registrations", "API access", "Accounting", "FLYTIMP", "Connection status", "Notifications", "Backups", "Security checks", "General", "Certificate", "Platform updates"])
  // The keyboard steps through the list in this order, so it must match the groups on screen.
  const order = commands.map((command) => groups.indexOf(command.hint))
  assert.deepEqual(order, [...order].sort((left, right) => left - right))
})

test("search ranks labels above descriptions, combines words and respects administrator access", () => {
  const admin = { variant: "admin", roles: ["Partner.Admin"], customerId: "a" }
  const commands = buildCommands(admin, [{ id: "b", name: "Device parts" }])
  assert.equal(filterCommands(commands, "device")[1].label, "Devices")
  assert.equal(filterCommands(commands, "device")[2].hint, "Customer")
  assert.equal(filterCommands(commands, "smtp email")[0].label, "Notifications")
  assert.equal(filterCommands(commands, "client secret")[0].label, "App registrations")
  assert.equal(filterCommands(commands, "entra expiry")[0].label, "App registrations")
  assert.ok(commands.filter(c => c.hint === "Setting").every(c => c.href.includes("customerId=a")))
  assert.deepEqual(filterCommands(buildCommands({ ...admin, roles: ["Partner.DeviceOperator"] }), "client secrets"), [])
  const unknown = buildCommands({ ...admin, customerId: undefined, unavailableId: "missing" })
  assert.ok(unknown.every(c => c.hint !== "Action" && c.href.includes("customerId=missing")))
})

test("Activity requires an available history area in both navigation and search", () => {
  for (const role of ["Customer.Viewer", "Customer.DeviceOperator", "Customer.LicenseManager", "Customer.BillingReader", "Customer.Admin", "Partner.Admin", "Partner.DeviceOperator"]) {
    for (let mask = 0; mask < 16; mask++) {
      const input = { variant: role.startsWith("Partner.") ? "admin" : "customer", roles: [role],
        autopilotEnabled: Boolean(mask & 1), licensesEnabled: Boolean(mask & 2), azureEnabled: Boolean(mask & 4), billingEnabled: Boolean(mask & 8) }
      const expected = input.variant === "admin" || role === "Customer.Admin" ||
        (input.autopilotEnabled && ["Customer.Viewer", "Customer.DeviceOperator"].includes(role)) ||
        ((input.licensesEnabled || input.azureEnabled) && ["Customer.Viewer", "Customer.LicenseManager"].includes(role))
      assert.equal(linked(input).includes("activity"), expected, JSON.stringify(input))
      assert.equal(filterCommands(buildCommands(input), "activity").length, Number(expected), JSON.stringify(input))
    }
  }
})

test("only customer administrators can reopen portal modules with all services off", () => {
  const links = (...roles) => items({ variant: "customer", roles, autopilotEnabled: false }).map(item => item.href)
  assert.deepEqual(links("Customer.Admin"), ["/dashboard", "/activity", "/settings/modules"])
  for (const role of ["Customer.Viewer", "Customer.DeviceOperator", "Customer.LicenseManager", "Customer.BillingReader", "Partner.Admin"])
    assert.ok(!links(role).includes("/settings/modules"))
})

test("Change requests are for partner administrators and for customers that turned it on for a person with the right", () => {
  const customer = { variant: "customer", roles: ["Customer.Viewer"], licensesEnabled: true }
  for (const changesEnabled of [undefined, false]) assert.ok(!linked({ ...customer, changesEnabled }).includes("changes"))
  assert.deepEqual(linked({ ...customer, changesEnabled: true }), ["overview", "licenses", "devices", "orders", "changes", "activity"])
  assert.equal(items({ ...customer, changesEnabled: true }).find((item) => item.key === "changes").href, "/change-requests")
  assert.ok(!linked({ variant: "admin", roles: ["Partner.DeviceOperator"], changesEnabled: true }).includes("changes"))
  assert.equal(buildLinks({ variant: "admin", roles: ["Partner.Admin"], customerId: "a&b" }).changes, "/msp/change-requests?customerId=a%26b")
  assert.equal(buildLinks({ variant: "customer", roles: [], preview: true }).changes, "/preview/customer-change-requests")
  const page = buildCommands({ ...customer, changesEnabled: true }).find((command) => command.label === "Change requests")
  assert.deepEqual(target(page), { label: "Change requests", hint: "Page", href: "/change-requests" })
})
