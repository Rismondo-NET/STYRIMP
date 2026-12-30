import { formatDateTime } from "./datetime.ts"
import { buildLinks, type NavigationInput } from "./navigation.ts"

export type LicenseSync = { licensesSyncEnabled: boolean; licensesLastSyncSuccessAt?: string | null; licensesLastSyncStatus?: string | null
  /** The worker leaves this customer out because Licenses is off or the customer is not active. */
  syncPaused?: boolean }
type Links = Pick<ReturnType<typeof buildLinks>, "orders" | "azure" | "subscriptions" | "devices" | "overview" | "customer" | "updates">
export type AttentionItem = {
  /** Names the condition, so a silenced alert returns when the condition changes. */
  id: string
  state: "error" | "attention"
  text: string
  href: string
  action: string
  customer?: string
  due?: string
  /** Says that something could not be read. It is gone after the next good read, so it cannot be silenced. */
  transient?: true
  /** The instant a deadline passes. Alerts with one are listed with the earliest first. */
  until?: string
  /** What a return window alert claims. The browser re-checks it while the page stays open, see `liveWindow`. */
  window?: WindowClaim
}

/** The deadlines an alert states and the sync they were read from. */
export type WindowClaim = { readAt: string; syncedAt: string | null; closing: ReturnWindows["closing"]; syncHref: string }

/**
 * Return windows that close within 48 hours, from the last sync. The deadline says until when Microsoft allows a cancellation
 * or seat reduction. It says nothing about how many seats can be returned.
 */
export type ReturnWindows = { syncNeeded: boolean; count: number; closing: { id: string; until: string; name?: string | null }[]
  /** The sync that the answer belongs to. */
  syncedAt?: string | null
  /** When the answer was read, if it is not the time of the page. */
  readAt?: string }

/** The same limit as the server: data from a sync older than this cannot say that a window is open. */
export const windowFreshness = 48 * 3_600_000

/** The newest times tell a new request from the one it replaced, although the count is the same. */
export type RequestFacts = { waiting: number | null; toOrder?: number; newestWaitingAt?: string | null; newestApprovedAt?: string | null
  /** Open requests at renewal that staff have to schedule or check. Only partner administrators receive them. */
  renewals?: { dueSoon: number; due: number; needsReview: number; newestAt?: string | null; nextDate?: string | null } }

type Facts = {
  status?: string | null
  moduleError?: string | null
  licenses: (Partial<LicenseSync> & {
    hasSubscriptions: boolean
    suspended: number | null
    names?: string[]
    suspendedIds?: string[]
    /** Subscription ID and end day, so a silenced alert returns for the next term. */
    endingKeys?: string[]
    renewingKeys?: string[]
    /** Only partner administrators receive it. */
    returnWindows?: ReturnWindows | null
  } & RequestFacts) | null
  azureRequests?: RequestFacts | null
  devices: { unidentified: number | null; partial?: boolean; savedAt?: string[]; syncedAt?: string | null; automatic?: boolean } | null
}

export const overviewDate = formatDateTime

const windowCount = (n: number) => `${n} return ${n === 1 ? "window" : "windows"}`
const when = (until: string) => `${overviewDate(until)} Vienna time`

/** Names at most three subscriptions with their deadlines. It never states a number of seats. */
export function windowText(closing: ReturnWindows["closing"], syncedAt?: string | null) {
  const label = (w: ReturnWindows["closing"][number]) => w.name?.trim() || "A subscription"
  const lead = closing.length === 1 ? `Return window open until ${when(closing[0].until)}: ${label(closing[0])}.`
    : `${closing.length} return windows close within 48 hours: ${closing.slice(0, 3).map(w => `${label(w)} until ${when(w.until)}`).join("; ")}${closing.length > 3 ? ` and ${closing.length - 3} more` : ""}.`
  return `${lead} Prepare a change in Subscriptions to see how many seats can be returned.${syncedAt ? ` Last synced ${overviewDate(syncedAt)}.` : ""}`
}

/**
 * The alert as it holds at `now`: a window that has closed is gone, and once the sync it was read from is older than 48 hours
 * no window counts as open any more. The alert then only asks for a sync. Without a claim the alert is unchanged.
 */
export function liveWindow(item: AttentionItem, now: number): AttentionItem | null {
  const claim = item.window
  if (!claim) return item
  const ahead = claim.closing.filter(w => Date.parse(w.until) > now)
  if (!ahead.length) return null
  const synced = Date.parse(claim.syncedAt ?? "")
  if (Number.isFinite(synced) && now - synced <= windowFreshness)
    return ahead.length === claim.closing.length ? item : { ...item, text: windowText(ahead, claim.syncedAt), until: ahead[0].until }
  const rest: AttentionItem = { ...item }
  delete rest.window
  delete rest.until
  return { ...rest, text: `Sync needed to check up to ${windowCount(ahead.length)}. ${claim.syncedAt ? `Licenses were last synced on ${overviewDate(claim.syncedAt)}.` : "Licenses have never been synced."}`,
    href: claim.syncHref, action: "Open license sync" }
}

/** Alerts as they hold at `now`. */
export const liveAttention = (items: AttentionItem[], now: number) => items.flatMap(item => liveWindow(item, now) ?? [])

/** The instants at which an alert changes by itself: a deadline, and the end of the 48 hours of its sync. */
export const windowChanges = (items: AttentionItem[]) => items.flatMap(item => item.window
  ? [...item.window.closing.map(w => Date.parse(w.until)), Date.parse(item.window.syncedAt ?? "") + windowFreshness + 1].filter(Number.isFinite) : [])

export function staleSync(sync?: Partial<LicenseSync> | null, readAt?: string) {
  const now = readAt ? Date.parse(readAt) : Date.now()
  return Boolean(sync?.licensesSyncEnabled && sync.licensesLastSyncSuccessAt
    && now - Date.parse(sync.licensesLastSyncSuccessAt) > 6 * 60 * 60 * 1000)
}

const status = (value?: string | null) => value?.trim().toLowerCase() ?? ""

/** Overview supplies live facts, other pages supply the stored summary. Count one row per condition. */
export function buildAttention({ status: customerStatus, moduleError, licenses, azureRequests, devices }: Facts, links: Links, partnerAdmin = false, readAt?: string): AttentionItem[] {
  const items: AttentionItem[] = []
  const issue = (id: string, text: string, href: string, action: string, state: AttentionItem["state"] = "attention", transient?: true) =>
    items.push({ id, text, href, action, state, ...(transient && { transient }) })
  const time = (value?: string | null) => value ? Date.parse(value) : ""

  const inactive = Boolean(customerStatus) && status(customerStatus) !== "active"
  if (inactive)
    issue(`status:${status(customerStatus)}`, `This customer is ${status(customerStatus).replaceAll("_", " ")}. Its users cannot sign in.`,
      partnerAdmin ? links.customer : links.overview, partnerAdmin ? "Review customer" : "Open Overview")
  if (moduleError) issue("access", "Module access could not be loaded. Check access again on Overview.", links.overview, "Open Overview", "error", true)
  const requests = licenses ?? azureRequests
  if (requests) {
    const { waiting, toOrder, newestWaitingAt, newestApprovedAt } = requests
    const href = links.orders
    if (waiting == null) issue("requests-unavailable", "Requests could not be loaded. Open the request list to try again.", href, "Open requests", "error", true)
    else if (waiting) issue(`requests:${waiting}:${time(newestWaitingAt)}`, `${waiting} ${waiting === 1 ? "request is" : "requests are"} waiting for approval.`, href, "Review requests")
    const renewals = partnerAdmin ? requests.renewals : undefined
    if (renewals?.needsReview) issue(`renewal-review:${renewals.needsReview}:${time(renewals.newestAt)}`,
      `${renewals.needsReview} ${renewals.needsReview === 1 ? "renewal request needs" : "renewal requests need"} a check. Review ${renewals.needsReview === 1 ? "it" : "them"} in Orders.`, href, "Check renewal requests")
    if (renewals?.due) issue(`renewal-due:${renewals.due}:${time(renewals.newestAt)}`,
      `${renewals.due} ${renewals.due === 1 ? "renewal request is" : "renewal requests are"} due today. Review ${renewals.due === 1 ? "it" : "them"} in Orders.`, href, "Review renewal requests")
    if (renewals?.dueSoon) items.push({ id: `renewal-soon:${renewals.dueSoon}:${renewals.nextDate ?? ""}`, state: "attention", href, action: "Review renewal requests",
      text: `${renewals.dueSoon} ${renewals.dueSoon === 1 ? "renewal request is" : "renewal requests are"} due within 7 days. Review ${renewals.dueSoon === 1 ? "it" : "them"} in Orders.`,
      ...(renewals.nextDate && { due: renewals.nextDate }) })
    if (partnerAdmin && toOrder) issue(`to-order:${toOrder}:${time(newestApprovedAt)}`, `${toOrder} approved ${toOrder === 1 ? "request" : "requests"} to order in Partner Center.`, href, "Review approved requests")
  }
  if (licenses) {
    const { suspended, suspendedIds, names, licensesLastSyncSuccessAt } = licenses
    if (suspended == null) issue("subscriptions-unavailable", "Subscriptions could not be loaded. Try again in Licenses.", links.subscriptions, "Open subscriptions", "error", true)
    else if (suspended) {
      const products = names?.length ? ` (${names.join(", ")}${suspended > names.length ? ` and ${suspended - names.length} more` : ""})` : ""
      issue(`suspended:${suspended}:${[...suspendedIds ?? []].sort().join()}`, `${suspended} ${suspended === 1 ? "subscription is" : "subscriptions are"} suspended${products}.`,
        `${links.subscriptions}&status=suspended`, "Review suspended subscriptions")
    }
    for (const [filter, verb, keys] of [["ending", "end", licenses.endingKeys], ["renewing", "renew", licenses.renewingKeys]] as const) {
      if (!keys?.length) continue
      const subject = keys.length === 1 ? `1 subscription ${verb}s` : `${keys.length} subscriptions ${verb}`
      items.push({ id: `${filter}:${keys.length}:${[...keys].sort().join()}`, text: `${subject} within 30 days.`,
        href: `${links.subscriptions}&renewal=${filter}`, action: `Review ${filter} subscriptions`, state: "attention",
        due: keys.map(key => key.slice(-10)).sort()[0] })
    }
    const windows = partnerAdmin && licenses.licensesSyncEnabled !== false && !licenses.syncPaused && !inactive && licenses.returnWindows
      && Number.isInteger(licenses.returnWindows.count) && licenses.returnWindows.count > 0 ? licenses.returnWindows : null
    const closing = windows && !windows.syncNeeded && Array.isArray(windows.closing)
      ? windows.closing.filter(w => Number.isFinite(Date.parse(w.until))).sort((a, b) => Date.parse(a.until) - Date.parse(b.until)) : []
    if (closing.length) {
      const claim: WindowClaim = { readAt: windows!.readAt ?? readAt ?? new Date().toISOString(), syncedAt: windows!.syncedAt ?? licensesLastSyncSuccessAt ?? null, closing, syncHref: `${links.customer}#sync` }
      items.push({ id: `window:${closing.length}:${closing.map(w => `${w.id}@${w.until}`).sort().join()}`, state: "attention", until: closing[0].until,
        text: windowText(closing, claim.syncedAt), href: `${links.subscriptions}&renewal=window`, action: "Review return windows", window: claim })
    }
    // Only the partner can start a manual sync, so a customer reads how old the figures are and nothing else.
    // While the sync is paused nobody can clear an alert about it, so there is none. The figures keep their date.
    const failed = ["failed", "error"].includes(status(licenses.licensesLastSyncStatus))
    const off = licenses.licensesSyncEnabled === false && licenses.hasSubscriptions
    const from = licensesLastSyncSuccessAt ? `Licenses were last synced on ${overviewDate(licensesLastSyncSuccessAt)}.` : "Licenses have never been synced."
    // Return windows that cannot be checked are part of this alert, so a customer has one alert about the sync.
    const unchecked = windows?.syncNeeded ? windows.count : 0
    if (!licenses.syncPaused && !inactive && (failed || off || unchecked || staleSync(licenses, readAt))) {
      const cause = !partnerAdmin ? " The figures can be out of date." : failed ? " The latest attempt failed." : off ? " The automatic sync is turned off." : " No automatic sync has succeeded since. Sync now, or check background jobs in Settings."
      const windowNote = unchecked ? ` Sync needed to check up to ${unchecked} return ${unchecked === 1 ? "window" : "windows"}.` : ""
      issue(`sync:${failed ? "failed" : off ? "off" : "old"}:${licensesLastSyncSuccessAt ?? ""}${unchecked ? `:windows${unchecked}` : ""}`, from + cause + windowNote, partnerAdmin ? `${links.customer}#sync` : links.subscriptions,
        partnerAdmin ? "Open license sync" : "Open subscriptions", failed ? "error" : "attention")
    }
  }
  if (devices) {
    const { partial, savedAt, unidentified, syncedAt, automatic } = devices
    if (unidentified == null) issue("devices-unavailable", "Devices could not be loaded. Try again in Devices.", links.devices, "Open devices", "error", true)
    if (automatic !== false && syncedAt && (readAt ? Date.parse(readAt) : Date.now()) - Date.parse(syncedAt) > 48 * 60 * 60 * 1000)
      issue(`devices-old:${syncedAt}`, `Devices were last synced on ${overviewDate(syncedAt)}. The figures can be out of date.`, links.devices, "Open devices")
    if (partial) issue(`devices-partial:${savedAt?.join() ?? ""}`, savedAt?.length ? `The device list includes saved data from ${savedAt.join(", ")}.` : "The device list is incomplete.", links.devices, "Refresh devices")
    if (unidentified) issue(`unidentified:${unidentified}`, `Partner Center did not return enough information to identify ${unidentified} ${unidentified === 1 ? "device" : "devices"}.${syncedAt ? ` Last synced ${overviewDate(syncedAt)}.` : ""}`, links.devices, "Review devices")
  }
  return items
}

/** Only partner administrators receive an update version, and only they can open the page it leads to. */
export function updateAttention(version: string, links: Pick<Links, "updates">): AttentionItem {
  return { id: `update:${version}`, text: `STYRIMP ${version} is available.`, href: links.updates, action: "Review update", state: "attention" }
}

export function recoveryAttention(links: { recovery: string }, paused: boolean | null): AttentionItem {
  if (paused === null) return { id: "access-recovery", state: "error", transient: true, text: "Access state could not be checked. Try again in Access recovery.", href: links.recovery, action: "Check access" }
  return { id: "access-recovery", state: "error", transient: true, text: "Customer access is paused. Review access before customers sign in again.", href: links.recovery, action: "Review access" }
}

export type AttentionSnapshot = { items: AttentionItem[]; readAt?: string; stored?: boolean; missingInventory?: boolean }

export function accessAttention(customer: { id: string; name: string; oldestPendingAt?: string | null; signInUnavailable?: boolean }, scope: NavigationInput, readAt?: string): AttentionItem[] {
  if (scope.variant !== "admin" || !scope.roles.includes("Partner.Admin")) return []
  const issues: AttentionItem[] = customer.signInUnavailable ? [{
    id: customer.id + ":customer-app", state: "error", customer: customer.name,
    text: "Customer sign-in is on but STYRIMP - Customer Portal is missing or unreadable.",
    action: "Check app registration", href: buildLinks(scope).customerSignIn,
  }] : []
  if (!customer.oldestPendingAt) return issues
  const time = Date.parse(customer.oldestPendingAt)
  const minutes = Math.max(0, Math.floor(((readAt ? Date.parse(readAt) : Date.now()) - time) / 60000))
  const age = minutes < 1 ? "less than a minute" : minutes < 60 ? `${minutes} min` : minutes < 1440 ? `${Math.floor(minutes / 60)} h` : `${Math.floor(minutes / 1440)} d`
  return [...issues, { id: `${customer.id}:access:${time}`, state: "attention", action: "Review access requests",
    customer: customer.name, text: `Oldest access request received ${age} ago.`,
    href: buildLinks({ ...scope, customerId: customer.id }).accessRequests }]
}

export function storedAttention(data: { readAt: string; staffCheckRequired?: boolean; accessPaused?: boolean | null; updateVersion?: string | null; customers: (Facts & { id: string; name: string; oldestPendingAt?: string | null; signInUnavailable?: boolean })[] }, scope: NavigationInput): AttentionSnapshot {
  if (!Number.isFinite(Date.parse(data.readAt)) || !Array.isArray(data.customers) ||
      (scope.customerId && (data.customers.length !== 1 || data.customers[0].id !== scope.customerId)) ||
      (scope.variant === "customer" && !scope.customerId)) throw new Error("Invalid alert scope.")
  let missingInventory = false
  const items = data.customers.flatMap((customer): AttentionItem[] => {
    if (!customer.id || !customer.name || !customer.status || customer.devices === undefined || customer.licenses === undefined ||
        (customer.licenses && (typeof customer.licenses.hasSubscriptions !== "boolean" || typeof customer.licenses.licensesSyncEnabled !== "boolean")))
      throw new Error("Incomplete alert data.")
    if (customer.devices && !customer.devices.syncedAt) missingInventory = true
    const links = buildLinks({ ...scope, customerId: customer.id })
    const items = buildAttention(customer, links, scope.variant === "admin" && scope.roles.includes("Partner.Admin"), data.readAt).map((item) => ({ ...item, id: `${customer.id}:${item.id}`, customer: customer.name }))
    return [...items, ...accessAttention(customer, scope, data.readAt)]
  })
  if (data.staffCheckRequired && scope.variant === "admin" && scope.roles.includes("Partner.Admin"))
    items.push({ id: "staff-check", state: "attention", transient: true, text: "Confirm staff membership before the next update.", href: buildLinks(scope).clientSecrets, action: "Open app registrations" })
  if (data.accessPaused !== undefined && data.accessPaused !== false && scope.variant === "admin" && scope.roles.includes("Partner.Admin")) items.unshift(recoveryAttention(buildLinks(scope), data.accessPaused))
  if (data.updateVersion && scope.variant === "admin") items.push(updateAttention(data.updateVersion, buildLinks(scope)))
  return { items, readAt: data.readAt, stored: true, missingInventory }
}
