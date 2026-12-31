import { formatDate, formatDateTime, viennaDayNumber } from "./datetime.ts"
import { buildLinks, type NavigationInput } from "./navigation.ts"
import { attentionOrder, recoveryAttention, storedAttention, type AttentionItem, type AttentionSnapshot } from "./overview-attention.ts"
import { deviceSyncFailed } from "./customers.ts"
import type { CustomerListItem } from "../types/customers"

/** `stalled` is a read that cannot happen, whose queueing was never confirmed, or that has no result 30 minutes after it was queued. `reason` then says why, or why a failure has no error. */
export type SyncProgress = { state: "none" | "queued" | "waiting" | "failed" | "stalled" | "done"; reason?: "jobs-off" | "nothing-on" | "late" | "not-queued" | "unconfirmed" | null
  customerId?: string | null; customerName?: string | null; startedAt: string | null; waitUntil: string | null }
/** Optional detail of the setup read. An answer of an older API has none, and a null value means that it could not be read. */
export type SetupDetail = {
  jobsEnabled?: boolean | null
  modulesChosen?: boolean | null
  pendingRequests?: number | null
  /** Active customers of the whole installation, whichever customer a page shows. */
  activeCustomers?: number | null
  backupEnabled?: boolean | null
  sync?: SyncProgress | null
}
export type Setup = Record<"connected" | "customer" | "synced" | "prices" | "backup" | "signIn" | "approved", boolean | null> & { configured: boolean; missingExpiry?: boolean | null; first?: SetupDetail | null }
export type StoredOverview = Parameters<typeof storedAttention>[0]

export function needsSetup(setup: Setup) {
  return setup.missingExpiry === true || ![setup.connected, setup.customer, setup.synced, setup.backup].every(value => value === true)
}

/** Where a step stands. A step that could not be read is unknown, and one that waits names who it waits for. */
export type StepState = "done" | "next" | "waiting" | "unknown"

/** Adds the mark that lets the page you open offer the way back to Overview. */
export function fromOverview(href: string) {
  const [path, hash] = href.split("#", 2)
  return `${path}${path.includes("?") ? "&" : "?"}from=overview${hash === undefined ? "" : "#" + hash}`
}

export type OptionalStep = {
  id: "prices" | "sign-in" | "approve"
  label: string
  note: string
  done: boolean | null
  state: StepState
  /** Who the step waits for, when it waits. */
  who?: string
  action: string
  href: string
  /** A second place to go for the same step. */
  also?: { label: string; href: string }
  /** The customer the link of the step opens, when the step is about one customer. */
  customer?: string
  /** Why the step cannot be started yet. */
  blocked?: string
}

type OptionalLinks = Pick<ReturnType<typeof buildLinks>, "priceLists" | "markup" | "customerSignIn" | "accessRequests" | "notifications">

const stateOf = (done: boolean | null): StepState => done ? "done" : done === null ? "unknown" : "next"

/** The steps after the required ones. Setup and the Next steps panel describe them in the same words. */
export function optionalSteps(setup: Setup, links: OptionalLinks): OptionalStep[] {
  const blocked = setup.configured ? setup.signIn === false ? "Turn on customer sign-in first." : undefined : "Set up STYRIMP - Customer Portal first."
  const asked = setup.first?.pendingRequests
  // With sign-in on, nobody to approve means that a person at the customer has not asked yet.
  const waiting = setup.approved === false && !blocked && setup.signIn === true && asked === 0
  return [
    { id: "prices", label: "Upload a price list", done: setup.prices, state: stateOf(setup.prices), href: fromOverview(links.priceLists), action: "Upload price list",
      note: "Optional. Customers see prices after you upload a list and set a markup.", also: { label: "Set markup", href: fromOverview(links.markup) } },
    { id: "sign-in", label: "Let customer staff sign in", done: setup.signIn, state: stateOf(setup.signIn), href: fromOverview(links.customerSignIn),
      action: setup.configured ? "Turn on sign-in" : "Set up customer app", note: "Optional. Without it, only partner staff use STYRIMP." },
    { id: "approve", label: "Approve the first request", done: setup.approved, state: setup.approved === false && waiting ? "waiting" : stateOf(setup.approved),
      who: waiting ? "a person at the customer" : undefined, href: fromOverview(links.accessRequests), action: "Review requests", blocked,
      note: waiting ? "Optional. Nobody has asked yet. Ask someone at the customer to sign in to the portal. STYRIMP sends no email about it."
        : typeof asked === "number" && asked > 0 && setup.approved === false ? `Optional. ${asked === 1 ? "One person has" : `${asked} people have`} asked for access. Check the account and organisation, then choose a role.`
        : "Optional. A request appears when a person signs in. Notifications can email you.", also: { label: "Open notifications", href: fromOverview(links.notifications) } },
  ]
}

/** What the Next steps panel offers once setup is finished. A step that could not be checked is left out, never shown as open, and a step that waits for another one is not listed before it. */
export function nextSteps(setup: Setup, links: OptionalLinks) {
  return optionalSteps(setup, links).filter(step => step.done === false && !step.blocked)
}

/** What the page of a customer who was just added says about the first read, from the stored record. */
export function addedNotice(setup: Setup | null | undefined, customerId: string) {
  const lead = "Adding a customer gives nobody portal access."
  const sync = setup?.first?.sync
  if (!setup || !setup.first || !sync) return `${lead} Could not check whether the first sync started. Check the last sync time under Sync with Partner Center.`
  if (sync.state !== "none" && sync.customerId === customerId) {
    if (sync.state === "queued") return `${lead} STYRIMP queued the first read of devices. It reads only and changes nothing at Microsoft. Reload this page in a minute.`
    if (sync.state === "waiting") return `${lead} Partner Center asked STYRIMP to wait${sync.waitUntil ? ` until ${formatDateTime(sync.waitUntil)} Vienna time` : ""}. The sync continues by itself.`
    if (sync.state === "failed") return sync.reason === "not-queued" ? `${lead} The first read could not be queued completely. The hourly sync reads this customer by itself, or choose Sync now under Sync with Partner Center.`
      : `${lead} The first read did not finish. Check the last sync under Sync with Partner Center and sync again.`
    if (sync.state === "stalled") return sync.reason === "jobs-off" ? `${lead} Background jobs are off, so the queued read waits. Turn them on in Settings > General, or choose Sync now under Sync with Partner Center.`
      : sync.reason === "nothing-on" ? `${lead} No sync is on for this customer now. Turn one on below, or choose Sync now under Sync with Partner Center.`
      : sync.reason === "unconfirmed" ? `${lead} STYRIMP could not confirm that the first read was queued. The hourly sync reads this customer by itself, or choose Sync now under Sync with Partner Center.`
      : `${lead} No result 30 minutes after the read was queued. Check the job server, or choose Sync now under Sync with Partner Center.`
    return `${lead} The first read finished. Review permissions below.`
  }
  if (setup.first.jobsEnabled === false) return `${lead} Background jobs are off, so nothing was synced. Turn them on in Settings > General, or choose Sync now under Sync with Partner Center.`
  return `${lead} Review permissions, then sync permitted services. The hourly sync also reads this customer.`
}

export type SetupStep = {
  id: string
  label: string
  state: StepState
  who?: string
  /** What is known and what to do about it. */
  note?: string
  action: string
  href: string
  also?: { label: string; href: string }
  /** The customer the link of the step opens, when the step is about one customer. */
  customer?: string
  /** Why the step cannot be started yet. */
  blocked?: string
  /** Counts toward closing the checklist. */
  required: boolean
  backup?: boolean
}

type SetupContext = {
  links: ReturnType<typeof buildLinks>
  accessRequests: string
  /** The active customer to open for the steps on its page. */
  target?: { id: string; name: string }
  customerLink?: (id: string) => string
  hasCustomers: boolean
  hasActive: boolean
  /** The customer the first read was queued for, when the list holds it. Its state is shown with this customer only. */
  syncCustomer?: { id: string; name: string }
}

/** The whole checklist from the first sign-in to a customer in service, built only from what the server read. */
export function setupSteps(setup: Setup, ctx: SetupContext): SetupStep[] {
  const { links, target } = ctx
  const first = setup.first ?? null
  const add = links.customers + "?add=1"
  const customerHere = (hash: string) => target && ctx.customerLink ? ctx.customerLink(target.id) + hash : undefined
  const noCustomer = setup.customer === false || (!ctx.hasCustomers && setup.customer !== true) ? "Add a customer first."
    : ctx.hasCustomers && !ctx.hasActive ? "Every customer is suspended. Reactivate one on its Customers page." : undefined
  const optional = optionalSteps(setup, { ...links, accessRequests: ctx.accessRequests })
  const [prices, signIn, approve] = optional

  const suspended = ctx.hasCustomers && !ctx.hasActive && setup.customer !== false
  const reactivate = suspended ? { label: "Open customers", href: fromOverview(links.customers) } : undefined
  // The first read belongs to one customer. Its state is shown with that customer and its link, never with another selected one.
  // When the list does not hold it, the state is not combined with anything.
  const read = first?.sync && first.sync.state !== "none" ? first.sync : null
  const readCustomer = read && ctx.syncCustomer && ctx.syncCustomer.id === read.customerId ? ctx.syncCustomer : undefined
  const progress = readCustomer ? read : null
  const syncCustomer = readCustomer ?? target
  const syncLink = syncCustomer && ctx.customerLink ? ctx.customerLink(syncCustomer.id) + "#sync" : undefined
  const sync = ((): Pick<SetupStep, "state" | "who" | "note" | "action" | "also"> => {
    const open = syncLink ? "Open sync" : "Choose customer"
    if (setup.synced === true) return { state: "done", action: open }
    if (setup.synced === null && progress?.state !== "queued" && progress?.state !== "waiting")
      return { state: "unknown", action: open, note: "Open the customer to see the time of the last sync." }
    if (progress?.state === "queued") return { state: "waiting", who: "STYRIMP", action: open,
      note: "The first read is queued on the background job server. It reads only and changes nothing at Microsoft. Reload Overview in a minute." }
    if (progress?.state === "waiting") return { state: "waiting", who: "Partner Center", action: open,
      note: `Partner Center asked STYRIMP to wait${progress.waitUntil ? ` until ${formatDateTime(progress.waitUntil)} Vienna time` : ""}. STYRIMP tries again by itself.` }
    if (progress?.state === "failed") return { state: "next", action: open, note: progress.reason === "not-queued"
      ? "The first read could not be queued completely. The hourly sync reads this customer by itself, or open the customer and choose Sync now."
      : "The first read did not finish. Open the customer to see why, then sync again." }
    if (progress?.state === "stalled") {
      if (progress.reason === "jobs-off") return { state: "next", action: open, also: { label: "Open general settings", href: fromOverview(links.general) },
        note: "Background jobs are off, so the queued read waits. Turn them on in Settings > General, or choose Sync now." }
      if (progress.reason === "nothing-on") return { state: "next", action: open, note: "No sync is on for this customer now. Turn one on, or choose Sync now." }
      if (progress.reason === "unconfirmed") return { state: "next", action: open,
        note: "STYRIMP could not confirm that the first read was queued. The hourly sync reads this customer by itself, or open the customer and choose Sync now." }
      return { state: "next", action: open, note: "No result 30 minutes after the read was queued. Check the job server, or choose Sync now." }
    }
    if (first?.jobsEnabled === false) return { state: "next", action: open, also: { label: "Open general settings", href: fromOverview(links.general) },
      note: "Background jobs are off, so nothing started by itself. Turn them on in Settings > General, or sync now." }
    return { state: "next", action: open, note: "Reads only. Nothing is ordered or changed at Microsoft." }
  })()

  const services: SetupStep = { id: "services", label: "Choose what the customer may use", required: false,
    state: noCustomer ? "next" : stateOf(first?.modulesChosen ?? null), blocked: noCustomer, also: noCustomer ? reactivate : undefined,
    href: fromOverview(customerHere("#portal-access") ?? links.customers), action: target ? "Review permissions" : "Choose customer",
    note: noCustomer ? undefined : first?.modulesChosen === false ? "Optional. A new customer starts with Devices only. Turn on Licenses, Azure or billing views if it needs them."
      : first?.modulesChosen == null ? "Open the customer to see which areas are on." : undefined }
  const steps: SetupStep[] = [
    { id: "partner-center", label: "Connect Partner Center", required: true, state: stateOf(setup.connected), href: fromOverview(add), action: "Find customers",
      note: setup.connected === null ? "Choose Find customers to read the list from Partner Center." : "Read the customer list from Partner Center." },
    { id: "customer", label: "Add your first customer", required: true, state: stateOf(setup.customer), href: fromOverview(add), action: "Add customer",
      note: setup.customer === null ? "Open Customers to see the list." : "Adding a customer gives nobody portal access." },
    services,
    { id: "sync", label: "Sync permitted services", required: true, ...sync, blocked: noCustomer, also: noCustomer ? reactivate : sync.also, href: fromOverview(syncLink ?? links.customers),
      note: noCustomer ? undefined : sync.note, customer: syncCustomer?.name },
    ...(setup.missingExpiry ? [{ id: "expiry", label: "Record the expiry date", required: true, state: "next" as const, href: fromOverview(links.clientSecrets), action: "Open app registrations",
      note: "Add missing dates to get reminders 30 days before expiry." }] : []),
    { id: "sign-in", label: signIn.label, required: false, state: signIn.state, href: signIn.href, action: signIn.action, note: signIn.state === "unknown" ? "Open the page to see whether sign-in is on." : signIn.note },
    { id: "approve", label: approve.label, required: false, state: approve.state, who: approve.who, href: approve.href, action: approve.action, blocked: approve.blocked,
      note: approve.state === "unknown" ? "Open the requests to see who is waiting." : approve.note, also: approve.blocked ? undefined : approve.also },
    { id: "prices", label: prices.label, required: false, state: prices.state, href: prices.href, action: prices.action, also: prices.also,
      note: prices.state === "unknown" ? "Open the page to see whether a list is active." : prices.note },
    { id: "backup", label: "Back up the workspace", required: true, state: stateOf(setup.backup), href: fromOverview(links.backups), action: "Open backups", backup: true,
      note: setup.backup === null ? "Open Backups to see what the host lists."
        : first?.backupEnabled === false ? "Run one backup and let it finish verification. Daily backups are off, so turn them on in Settings > Backups."
        : "Run one backup and let it finish verification. It uses your backup settings." },
  ]
  return steps
}

export function prioritize(items: AttentionItem[], readAt?: string) {
  for (const item of items) {
    if (!item.due || !readAt || !Number.isFinite(Date.parse(item.due))) continue
    const days = Date.parse(item.due) / 86_400_000 - viennaDayNumber(Date.parse(readAt))
    const remaining = days === 0 ? "today" : days === 1 ? "tomorrow" : `in ${days} days`
    item.text += ` Next date ${formatDate(item.due)} (${remaining}).`
  }
  return items.sort(attentionOrder)
}

type OverviewCustomer = Pick<CustomerListItem, "id" | "name" | "status" | "allowedModules" | "autopilotPartnerCenterLastFailedAt" | "autopilotPartnerCenterLastSyncedAt">
export type CustomerFigures = {
  groups: { ids: string[]; status: string; devices: boolean; licenses: boolean }[]
  active: number
  single: Pick<CustomerListItem, "id" | "name" | "status"> | null
  registered: number | null
  failures: Pick<CustomerListItem, "id" | "name" | "status" | "autopilotPartnerCenterLastFailedAt">[]
}

export function deviceIssue(customer: OverviewCustomer, scope: NavigationInput): AttentionItem[] {
  if (!customer.allowedModules.includes("autopilot") || !deviceSyncFailed(customer)) return []
  const links = buildLinks({ ...scope, customerId: customer.id })
  const admin = scope.roles.includes("Partner.Admin")
  return [{ customer: customer.name, id: customer.id + ":device-sync:" + customer.autopilotPartnerCenterLastFailedAt,
    state: "error", text: "Device sync failed. Check the last sync and try again.",
    href: admin ? links.customer + "#sync" : links.devices, action: admin ? "Review device sync" : "Open devices" }]
}

export function partnerSummary(source: CustomerListItem[] | CustomerFigures, data: StoredOverview | null, scope: NavigationInput, accessPaused: boolean | null = false): { active: number; registered: number | null; outdated: number; orders: number | null; snapshot: AttentionSnapshot } {
  const names = new Map(Array.isArray(data?.customers) ? data.customers.map(c => [c.id, c.name]) : [])
  const customers: OverviewCustomer[] = Array.isArray(source) ? source : source.groups.flatMap(group => group.ids.map(id => ({
    id, status: group.status, name: names.get(id) ?? "",
    allowedModules: [...(group.devices ? ["autopilot"] : []), ...(group.licenses ? ["licenses"] : [])],
  })))
  const active = customers.filter(c => c.status === "active")
  const devices = Array.isArray(source) ? source.filter(c => c.status === "active" && c.allowedModules.includes("autopilot")) : []
  const registered = devices.length && devices.every(c => c.autopilotPartnerCenterLastSyncedAt && Number.isInteger(c.autopilotPartnerCenterDeviceCount))
    ? devices.reduce((sum, c) => sum + c.autopilotPartnerCenterDeviceCount, 0) : null
  // The pause has its own read, so it stays on top even when the other alerts are unavailable.
  const paused = accessPaused === false ? [] : [recoveryAttention(buildLinks(scope), accessPaused)]
  const failures = Array.isArray(source) ? source.filter(c => c.allowedModules.includes("autopilot") && deviceSyncFailed(c))
    : source.failures.map(c => ({ ...c, allowedModules: ["autopilot"] }))
  const issues = failures.flatMap(c => deviceIssue(c, scope))
  const failed = new Set(failures.map(c => c.id))
  const figures = { active: active.length, registered: Array.isArray(source) ? registered : source.registered,
    outdated: failures.filter(c => c.status === "active").length }
  try {
    if (!data) throw new Error("Missing alerts")
    const rows = new Map(data.customers.map(c => [c.id, c]))
    if (rows.size !== customers.length || data.customers.length !== customers.length ||
        customers.some(c => rows.get(c.id)?.status !== c.status)) throw new Error("Customer list changed")
    // This page combines first reads of Devices and Licenses into one prompt below.
    const snapshot = storedAttention({ ...data, accessPaused: false }, scope, true)
    const orders = active.reduce((sum, c) => {
      const licenses = rows.get(c.id)?.licenses
      if (licenses?.waiting == null || licenses.toOrder == null || !Number.isInteger(licenses.waiting) || !Number.isInteger(licenses.toOrder)) throw new Error("Missing order counts")
      return sum + licenses.waiting + licenses.toOrder
    }, 0)
    const syncAlerts = new Set(snapshot.items.flatMap(item => item.live?.kind === "sync" ? [item.live.facts.scope?.idPrefix] : []))
    const missing = active.flatMap(c => {
      const row = rows.get(c.id)!
      // The overview groups include Azure-only customers, whose scheduled license sync is paused.
      const areas = [
        c.allowedModules.includes("autopilot") && !row.devices?.syncedAt && !failed.has(c.id) && "Devices",
        (c.allowedModules.includes("licenses") || c.allowedModules.includes("azure")) && !row.licenses?.licensesLastSyncSuccessAt
          && !syncAlerts.has(c.id + ":") && "Licenses",
      ].filter(Boolean)
      return areas.length ? [{ id: c.id + ":unsynced", state: "attention" as const, customer: c.name, transient: true as const,
        text: "No saved sync for " + areas.join(" and ") + ".", href: buildLinks({ ...scope, customerId: c.id }).customer + "#sync", action: "Review sync" }] : []
    })
    return { ...figures, orders, snapshot: { ...snapshot, items: [...paused, ...prioritize([...issues, ...snapshot.items, ...missing], data.readAt)] } }
  } catch {
    return { ...figures, orders: null, snapshot: { items: [...paused, ...issues, { id: "alerts-unavailable", transient: true as const,
      state: "error" as const, text: "Could not check requests and service alerts. Reload Overview to try again.",
      action: "Reload Overview", href: buildLinks({ ...scope, customerId: "all" }).overview }] } }
  }
}
