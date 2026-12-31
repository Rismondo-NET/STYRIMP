import { canManagePortalModules, customerCanView } from "./roles.ts"
import { settingGroups, settingLink } from "./settings-catalogue.ts"

export type NavKey = "overview" | "licenses" | "azure" | "devices" | "orders" | "changes" | "quotations" | "activity" | "customers" | "billing" | "settings"
export type NavItem = { key: NavKey; label: string; href?: string; /** The start of the label, for the narrow sidebar. */ short?: string }
export type NavGroup = { label: string | null; items: NavItem[] }
export type CommandIcon = NavKey | "action" | "customer"
/** `changesDevices` marks commands that need device changes to be turned on in this installation. */
export type Command = { label: string; hint: "Action" | "Page" | "Setting" | "Customer"; href: string; icon: CommandIcon; description?: string; changesDevices?: boolean }

export const COMMAND_GROUPS: readonly { hint: Command["hint"]; label: string }[] = [
  { hint: "Action", label: "Actions" }, { hint: "Page", label: "Pages" }, { hint: "Setting", label: "Settings" }, { hint: "Customer", label: "Customers" },
]

const pageDescriptions: Record<NavKey, string> = {
  overview: "Services, open work and recent changes",
  licenses: "Shop and current subscriptions",
  azure: "Azure plans and their subscriptions",
  devices: "Autopilot devices and groups",
  orders: "License and Azure requests",
  quotations: "Review non-binding license quotations",
  changes: "People, licenses, mailboxes and groups",
  activity: "Who changed what, and when",
  customers: "Access, modules and users",
  billing: "Estimated charges and renewals",
  settings: "Pricing, access, integrations, operations and platform",
}

export type NavigationInput = {
  variant: "customer" | "admin"
  roles: readonly string[]
  licensesEnabled?: boolean
  azureEnabled?: boolean
  billingEnabled?: boolean
  pricesEnabled?: boolean
  /** Customer pages: the module is on and this person has the right to request changes. */
  changesEnabled?: boolean
  /** Customer pages only. Partner staff reach devices through their own routes. Undefined when it could not be read. */
  autopilotEnabled?: boolean
  /** How the customer may order licenses. */
  commerceMode?: string | null
  /** Partner pages keep the customer that is being worked on. */
  customerId?: string | null
  /** Keep an unresolved address in links without enabling actions for it. */
  unavailableId?: string
  preview?: boolean
}

/** Where the partner console pages live. Every link to one of them starts with this. */
export const ADMIN_PREFIX = "/msp"

function withQuery(path: string, query: Record<string, string | null | undefined>) {
  const params = new URLSearchParams(Object.entries(query).filter((entry): entry is [string, string] => Boolean(entry[1])))
  return params.size ? `${path}?${params}` : path
}

export function buildLinks({ variant, customerId = null, unavailableId, preview = false }: NavigationInput) {
  const admin = variant === "admin"
  const customer = admin ? { customerId: customerId ?? unavailableId } : {}
  const paths = preview
    ? { overview: admin ? "/preview/admin-overview" : "/preview/dashboard", licenses: `/preview/${variant}-licenses`, devices: `/preview/${variant}-devices`, customers: "/preview/customers", customer: "/preview/customer", settings: "/preview/settings" }
    : { overview: admin ? `${ADMIN_PREFIX}/overview` : "/dashboard", licenses: admin ? `${ADMIN_PREFIX}/licenses` : "/licenses", devices: admin ? `${ADMIN_PREFIX}/devices/autopilot` : "/devices/autopilot/devices", customers: `${ADMIN_PREFIX}/customers`, customer: `${ADMIN_PREFIX}/customer`, settings: `${ADMIN_PREFIX}/settings` }
  return {
    overview: withQuery(paths.overview, customer),
    attention: `${withQuery(paths.overview, customer)}#attention`,
    licenses: withQuery(paths.licenses, customer),
    azure: withQuery(preview ? `/preview/${variant}-azure` : admin ? `${ADMIN_PREFIX}/azure` : "/azure", customer),
    quotations: preview ? "/preview/customer-quotations" : "/quotations",
    billing: withQuery(preview ? `/preview/${variant}-billing` : admin ? `${ADMIN_PREFIX}/billing` : "/billing", customer),
    subscriptions: withQuery(paths.licenses, { ...customer, tab: "subscriptions" }),
    activity: preview ? withQuery("/preview/activity", { variant, ...customer }) : withQuery(admin ? `${ADMIN_PREFIX}/activity` : "/activity", customer),
    changes: withQuery(preview ? `/preview/${variant}-change-requests` : admin ? `${ADMIN_PREFIX}/change-requests` : "/change-requests", customer),
    orders: withQuery(preview ? `/preview/${variant}-orders` : admin ? `${ADMIN_PREFIX}/orders` : "/orders", customer),
    devices: withQuery(paths.devices, customer),
    registerDevice: withQuery(paths.devices, { ...customer, upload: "single" }),
    priceLists: preview ? "/preview/price-lists" : `${ADMIN_PREFIX}/settings/price-lists`,
    markup: preview ? "/preview/pricing" : `${ADMIN_PREFIX}/settings/pricing`,
    customers: paths.customers,
    partnerCenter: paths.customers + "/partner-center",
    accessRequests: withQuery(preview ? "/preview/access-requests" : `${paths.customers}/access-requests`, { customerId: customerId ?? "all" }),
    customerSignIn: preview ? "/preview/customer-sign-in" : `${paths.settings}/customer-sign-in`,
    guests: withQuery(preview ? "/preview/customer-sign-in/former-guests" : `${paths.settings}/customer-sign-in/former-guests`, { customerId: customerId ?? "all" }),
    recovery: preview ? "/preview/access-recovery" : `${paths.settings}/customer-sign-in/recovery`,
    customer: withQuery(paths.customer, customer),
    customerReport: withQuery(paths.customer + "/report", customer),
    settings: admin ? paths.settings : preview ? "/preview/customer-modules" : "/settings/modules",
    clientSecrets: preview ? "/preview/client-secrets" : `${ADMIN_PREFIX}/settings/client-secrets`,
    accounting: preview ? "/preview/accounting" : `${ADMIN_PREFIX}/settings/accounting`,
    flytimp: preview ? "/preview/flytimp" : `${ADMIN_PREFIX}/settings/flytimp`,
    general: preview ? "/preview/general" : `${ADMIN_PREFIX}/settings/general`,
    region: preview ? "/preview/region" : `${ADMIN_PREFIX}/settings/region`,
    notifications: preview ? "/preview/notifications" : `${ADMIN_PREFIX}/settings/notifications`,
    connectionStatus: preview ? "/preview/connection-status" : `${ADMIN_PREFIX}/settings/connection-status`,
    securityChecks: preview ? "/preview/security-checks" : `${ADMIN_PREFIX}/settings/security-checks`,
    backups: preview ? "/preview/backups" : `${ADMIN_PREFIX}/settings/backups`,
    updates: preview ? "/preview/platform-updates" : `${ADMIN_PREFIX}/settings/updates`,
    api: preview ? "/preview/api-access" : `${ADMIN_PREFIX}/settings/api`,
    certificate: preview ? "/preview/platform-certificate" : `${ADMIN_PREFIX}/settings/certificate`,
  }
}

/** Navigation keeps the selected customer even on global pages. Platform-wide alerts keep their canonical URLs. */
export function buildConsoleLinks(input: NavigationInput) {
  const links = buildLinks(input)
  const customerId = input.customerId ?? input.unavailableId
  if (input.variant === "admin" && customerId) {
    for (const key of ["customers", "settings", "customerSignIn", "recovery", "accounting", "flytimp", "clientSecrets", "priceLists", "markup", "general", "region", "notifications", "updates", "connectionStatus", "securityChecks", "backups", "api", "certificate"] as const)
      links[key] = withQuery(links[key], { customerId })
  }
  return links
}

export function canChangeDevices(roles: readonly string[]) {
  return ["Partner.Admin", "Partner.DeviceOperator", "Customer.DeviceOperator", "Customer.Admin"].some((role) => roles.includes(role))
}

/** The server refuses requests of customers that may only look, so they are not offered. */
export function canOrderLicenses({ roles, licensesEnabled, commerceMode }: Pick<NavigationInput, "roles" | "licensesEnabled" | "commerceMode">) {
  return Boolean(licensesEnabled) && (commerceMode === "approval_required" || commerceMode === "self_service") &&
    ["Partner.Admin", "Customer.LicenseManager", "Customer.Admin"].some((role) => roles.includes(role))
}

/** Preserve the original scope even for an empty or repeated customerId, which the shell rejects. */
export function legacyOrdersHref(variant: NavigationInput["variant"], params?: {
  tab?: string; customerId?: string | string[]; requestId?: string; mode?: string
}, preview = false) {
  if (!["requests", "history"].includes(String(params?.tab ?? "").trim().toLowerCase())) return
  const path = buildLinks({ variant, roles: [], preview }).orders
  const query = new URLSearchParams()
  const customerId = params?.customerId
  if (customerId !== undefined) {
    for (const id of Array.isArray(customerId) ? customerId : [customerId]) query.append("customerId", id)
  }
  if (params?.requestId) query.set("requestId", params.requestId)
  if (preview && params?.mode) query.set("mode", params.mode)
  return query.size ? `${path}?${query}` : path
}

// Customer admins can still read user events with every module off.
export function customerActivityAreas(input: NavigationInput) {
  return {
    billing: Boolean(input.pricesEnabled && customerCanView(input.roles, "licenses")),
    devices: Boolean(input.autopilotEnabled && customerCanView(input.roles, "devices")),
    licenses: Boolean((input.licensesEnabled || input.azureEnabled) && customerCanView(input.roles, "licenses")),
    users: customerCanView(input.roles, "users"),
  }
}

/** The one definition of the sidebar. An item without a link is a module that has not been built yet. */
export function buildNavigation(input: NavigationInput): NavGroup[] {
  const links = buildConsoleLinks(input)
  const admin = input.variant === "admin"
  const partnerAdmin = admin && input.roles.includes("Partner.Admin")
  const licenses = admin ? partnerAdmin : input.licensesEnabled
  const azure = admin ? partnerAdmin : input.azureEnabled === true
  const billing = admin ? partnerAdmin : input.billingEnabled === true
  const changes = admin ? partnerAdmin : input.changesEnabled === true
  const devices = admin || (input.autopilotEnabled !== false && customerCanView(input.roles, "devices"))
  const history = admin || Object.values(customerActivityAreas(input)).some(Boolean)
  const groups: NavGroup[] = [
    { label: null, items: [{ key: "overview", label: "Overview", href: links.overview }] },
    { label: "Services", items: [
      ...(licenses ? [{ key: "licenses", label: "Licenses", href: links.licenses } as const] : []),
      ...(azure ? [{ key: "azure", label: "Azure subscriptions", short: "Azure", href: links.azure } as const] : []),
      ...(devices ? [{ key: "devices", label: "Devices", href: links.devices } as const] : []),
    ] },
    { label: "Operations", items: [
      ...(licenses || azure ? [{ key: "orders", label: "Orders", href: links.orders } as const] : []),
      ...(!admin && input.pricesEnabled && customerCanView(input.roles, "licenses") ? [{ key: "quotations", label: "Quotations", href: links.quotations } as const] : []),
      ...(changes ? [{ key: "changes", label: "Change requests", short: "Change", href: links.changes } as const] : []),
      ...(history ? [{ key: "activity", label: "Activity", href: links.activity } as const] : []),
    ] },
    { label: "Administration", items: [
      ...(partnerAdmin ? [{ key: "customers", label: "Customers", href: links.customers } as const] : []),
      ...(billing ? [{ key: "billing", label: "Billing", href: links.billing } as const] : []),
      ...(partnerAdmin ? [{ key: "settings", label: "Settings", href: links.settings } as const] : []),
      ...(!admin && canManagePortalModules(input.roles) ? [{ key: "settings", label: "Portal modules", short: "Portal", href: links.settings } as const] : []),
    ] },
  ]
  return groups.filter((group) => group.items.length)
}

export function buildCommands(input: NavigationInput, customers: readonly { id: string; name: string }[] = []): Command[] {
  const links = buildConsoleLinks(input)
  const partnerAdmin = input.variant === "admin" && input.roles.includes("Partner.Admin")
  const licenses = input.variant === "admin" ? partnerAdmin : input.licensesEnabled
  const azure = input.variant === "admin" ? partnerAdmin : input.azureEnabled
  function description(key: NavKey) {
    if (key === "settings" && input.variant === "customer") return "Choose which areas your organisation can open"
    if (key === "billing" && input.variant === "customer") return "Estimated recurring charges"
    if (key === "orders" && !licenses) return "Azure requests"
    if (key === "orders" && !azure) return "License requests"
    return pageDescriptions[key]
  }
  const pages: Command[] = buildNavigation(input).flatMap(group => group.items)
    .flatMap((item): Command[] => item.href ? [{
      label: item.label, hint: "Page", href: item.href, icon: item.key, description: description(item.key),
    }] : [])
  if (partnerAdmin) {
    pages.push(...settingGroups.flatMap(group => group.items).map((item): Command =>
      ({ label: item.label, hint: "Setting", href: settingLink(links, item.key), icon: "settings", description: item.detail })))
  }
  // Without a customer an action would land on whichever customer comes first.
  const scoped = input.variant === "customer" || Boolean(input.customerId)
  const actions: Command[] = scoped ? [
    ...(canOrderLicenses({ ...input, licensesEnabled: licenses }) ? [{ label: "Order licenses", hint: "Action", href: links.licenses, icon: "action", description: "Choose products and submit a request" } as const] : []),
    ...(canChangeDevices(input.roles) && (input.variant === "admin" || input.autopilotEnabled) ? [{ label: "Register Autopilot device", hint: "Action", href: links.registerDevice, icon: "action", description: "Serial number, product ID or hardware hash", changesDevices: true } as const] : []),
  ] : []
  const switches: Command[] = input.variant === "admin"
    ? customers.map((customer) => ({ label: customer.name, hint: "Customer", href: buildLinks({ ...input, customerId: customer.id }).overview, icon: "customer" }))
    : []
  return [...actions, ...pages, ...switches]
}

/** Where the browser reads whether this installation may change the devices of the customer in view. */
export function deviceCapabilitiesPath({ variant, customerId }: Pick<NavigationInput, "variant" | "customerId">) {
  return customerId ? `/api/v1/${variant === "admin" ? "admin/" : ""}customers/${encodeURIComponent(customerId)}/devices/autopilot/capabilities` : undefined
}

export function withoutDeviceChanges(commands: readonly Command[]) {
  return commands.filter((command) => !command.changesDevices)
}

const aliases: Record<string, string> = {
  Activity: "history audit events", "Change requests": "users mailbox shared group distribution license person", Devices: "hardware csv upload", Notifications: "smtp email",
  "App registrations": "client secret client secrets entra password expiry", Customers: "tenant organisation", Orders: "approvals",
  "Register Autopilot device": "csv upload", Certificate: "tls https",
  "Markup and customers": "customer pricing margin", "Price lists": "billing import csv", "API access": "token", Backups: "restore retention",
}

export function filterCommands(commands: readonly Command[], query: string) {
  const words = query.trim().toLowerCase().split(/\s+/).filter(Boolean)
  const labels: Command[] = []
  const other: Command[] = []
  for (const command of commands) {
    const label = command.label.toLowerCase()
    const terms = [label, command.description, command.hint === "Customer" ? "" : aliases[command.label]].join(" ").toLowerCase()
    if (words.every(word => label.includes(word))) labels.push(command)
    else if (words.every(word => terms.includes(word))) other.push(command)
  }
  return [...labels, ...other]
}
