import { formatDateTime } from "./datetime.ts"
import { buildLinks, type NavigationInput } from "./navigation.ts"
import { decidingTerm, seenTermOf, storedTerm, type TermAnswer } from "./reducible-seats.ts"

type InventoryState = "current" | "stale" | "failed" | "unchecked"
export type LicenseSync = { inventoryState?: InventoryState; licensesSyncEnabled: boolean; licensesLastSyncSuccessAt?: string | null; licensesLastSyncStatus?: string | null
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
  inventoryNote?: string
  /** The browser ages subscriptions and deadlines against the same snapshot as the sync alert. */
  live?: { kind: "window" | "sync" | "inventory" | "request"; facts: LiveLicenses }
}

/** Everything `licenseAlerts` needs. It is the snapshot of the server, so the same facts give the same alerts at any time. */
export type LiveLicenses = {
  /** The time of the server when the facts were read. */
  readAt: string
  sync: Partial<LicenseSync> & { hasSubscriptions: boolean }
  /** Null when the customer gets no return window alert at all. */
  returnWindows: ReturnWindows | null
  partnerAdmin: boolean
  inactive: boolean
  links: { customer: string; subscriptions: string }
  /** The subscriptions of the ending and renewing alerts, and what was read for them. */
  due?: Pick<AttentionLicenses, "endingKeys" | "renewingKeys" | "termEnds">
  /** Lists of several customers add the customer to the ids and the alerts. */
  scope?: { idPrefix: string; customer?: string; firstSyncHandled?: boolean }
}

/**
 * Return windows that close within 48 hours, from the last sync. The deadline says until when Microsoft allows a cancellation
 * or seat reduction. It says nothing about how many seats can be returned.
 */
export type ReturnWindows = { syncNeeded: boolean; count: number; closing: { id: string; until: string; name?: string | null }[]
  /** The sync that the answer belongs to. */
  syncedAt?: string | null
  /** When the answer was read, if it is not the time of the page. */
  readAt?: string }

const inventoryFreshness = 6 * 3_600_000

/** The newest times tell a new request from the one it replaced, although the count is the same. */
export type RequestFacts = { waiting: number | null; toOrder?: number; newestWaitingAt?: string | null; newestApprovedAt?: string | null
  differingRequestIds?: string[] | null
  oldestDifferenceAt?: string | null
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
    /** Stored reads for the keys above. A key without an entry is unknown. Only partner administrators receive it. */
    termEnds?: (TermAnswer & { key: string; subscriptionId?: string })[] | null
    /** Only partner administrators receive it. */
    returnWindows?: ReturnWindows | null
  } & RequestFacts) | null
  azureRequests?: RequestFacts | null
  devices: { unidentified: number | null; partial?: boolean; savedAt?: string[]; syncedAt?: string | null; automatic?: boolean } | null
}

export type AttentionLicenses = NonNullable<Facts["licenses"]>
export const overviewDate = formatDateTime

type TermEnd = NonNullable<AttentionLicenses["termEnds"]>[number]

/** One subscription of an alert, by the same rule as its row and drawer: a newer live read of this page counts. */
function termEnd(entry: TermEnd, now: number, syncedAt?: string | null) {
  // The key ends with the term day the alert is about.
  const answer = decidingTerm(entry, seenTermOf(entry.subscriptionId), syncedAt, undefined, entry.key.slice(-10))
  return { key: entry.key, label: storedTerm(answer, now)?.label ?? "Unknown", checkedAt: answer?.readAt ?? answer?.attemptedAt }
}

/** What was read for a group of due subscriptions, with the oldest of the read times. A value expires while a page is open. */
function termEndText(keys: string[], answers: ReturnType<typeof termEnd>[]) {
  const read = answers.filter(term => term.label !== "Unknown")
  const counts = new Map<string, number>()
  for (const term of read) counts.set(term.label, (counts.get(term.label) ?? 0) + 1)
  const unknown = keys.length - read.length
  if (unknown) counts.set("Unknown", unknown)
  const summary = [...counts].map(([label, count]) => keys.length === 1 ? label : `${label} (${count})`).join(", ")
  const oldest = read.flatMap(term => term.checkedAt ?? []).sort((left, right) => Date.parse(left) - Date.parse(right))[0]
  return `End of term: ${summary}.${oldest ? ` ${read.length > 1 ? "Oldest check" : "Checked"} ${when(oldest)}.` : ""}`
}

const dueFilters = ["ending", "renewing"] as const

function dueText(filter: typeof dueFilters[number], { due, sync }: Pick<LiveLicenses, "due"> & { sync?: LiveLicenses["sync"] }, now: number) {
  const keys = (filter === "ending" ? due?.endingKeys : due?.renewingKeys) ?? []
  const subject = keys.length === 1 ? "1 subscription is" : `${keys.length} subscriptions are`
  const answers = due?.termEnds?.filter(term => keys.includes(term.key))
    .map(term => termEnd(term, now, sync?.licensesLastSyncSuccessAt))
  const answered = answers && keys.every(key => answers.some(term => term.key === key && term.label !== "Unknown"))
  const setting = filter === "renewing" ? "on" : answered ? "off" : "off. Check what happens at term end"
  return `${subject} due within 30 days with auto-renew ${setting}.${answers ? ` ${termEndText(keys, answers)}` : ""}`
}

const windowCount = (n: number) => `${n} return ${n === 1 ? "window" : "windows"}`
const when = (until: string) => `${overviewDate(until)} Vienna time`

/** Names at most three subscriptions with their deadlines. It never states a number of seats. */
export function windowText(closing: ReturnWindows["closing"], syncedAt?: string | null, confirmed = true) {
  const label = (w: ReturnWindows["closing"][number]) => w.name?.trim() || "A subscription"
  const lead = closing.length === 1 ? `${confirmed ? "Return window open until" : "Recorded return deadline"} ${when(closing[0].until)}: ${label(closing[0])}.`
    : `${closing.length} ${confirmed ? "return windows close" : "recorded return deadlines"} within 48 hours: ${closing.slice(0, 3).map(w => `${label(w)} until ${when(w.until)}`).join("; ")}${closing.length > 3 ? ` and ${closing.length - 3} more` : ""}.`
  if (!confirmed) return `${lead} Sync licenses before acting on this information.`
  return `${lead} Prepare a change in Subscriptions to see how many seats can be returned.${syncedAt ? ` Last synced ${overviewDate(syncedAt)}.` : ""}`
}

const byDeadline = (left: { until: string }, right: { until: string }) => Date.parse(left.until) - Date.parse(right.until)

/** The schedule is independent of the age of a successful manual or automatic read.
 * A future timestamp cannot become trustworthy just because the page stayed open. */
function inventoryState({ sync, readAt }: LiveLicenses, now: number): InventoryState {
  if (sync.inventoryState === "failed" || ["failed", "error", "throttled"].includes(status(sync.licensesLastSyncStatus))) return "failed"
  const at = Date.parse(sync.licensesLastSyncSuccessAt ?? "")
  if (!Number.isFinite(at) || at > Date.parse(readAt)) return "unchecked"
  return now - at > inventoryFreshness ? "stale" : sync.inventoryState ?? "current"
}

function inventoryNote(facts: LiveLicenses, now: number) {
  const { sync, inactive, readAt } = facts
  const at = sync.licensesLastSyncSuccessAt
  const schedule = !facts.partnerAdmin ? "" : inactive || sync.syncPaused ? " Automatic sync is paused." : sync.licensesSyncEnabled === false ? " Auto-sync is off." : ""
  if (!at || !(Date.parse(at) <= Date.parse(readAt))) return "License inventory not checked." + schedule
  const current = inventoryState(facts, now) === "current"
  return (current ? `License inventory from ${when(at)}.` : `Based on data from ${when(at)}, not confirmed since.`) + schedule
}

/** A sync failure changes confidence in the deadline, never its identity or priority. */
export function licenseAlerts(facts: LiveLicenses, now: number): AttentionItem[] {
  const { sync, returnWindows, partnerAdmin, links, scope, readAt } = facts
  if (facts.inactive) return []
  const read = Date.parse(readAt)
  const state = inventoryState(facts, read)
  const last = sync.licensesLastSyncSuccessAt
  const synced = returnWindows?.syncedAt ?? last
  const at = Date.parse(synced ?? "")
  const reliableDate = at === Date.parse(last ?? "") && at <= read
  const ahead = (returnWindows && !returnWindows.syncNeeded && Array.isArray(returnWindows.closing) ? returnWindows.closing : [])
    .filter(window => Date.parse(window.until) > now).sort(byDeadline)
  const closing = reliableDate ? ahead : []
  const unchecked = returnWindows?.syncNeeded ? returnWindows.count : reliableDate ? 0 : ahead.length
  const items: AttentionItem[] = []
  const add = (kind: "window" | "sync", item: AttentionItem) =>
    items.push({ ...item, id: (scope?.idPrefix ?? "") + item.id, ...(scope?.customer && { customer: scope.customer }), live: { kind, facts } })

  if (closing.length) {
    const current = inventoryState(facts, now) === "current"
    const note = !current || sync.syncPaused || sync.licensesSyncEnabled === false
    add("window", { id: `window:${closing.length}:${closing.map(window => `${window.id}@${window.until}`).sort().join()}`, state: "attention", until: closing[0].until,
      text: windowText(closing, note ? null : synced, current),
      ...(note && { inventoryNote: inventoryNote(facts, now) }),
      href: current ? `${links.subscriptions}&renewal=window` : `${links.customer}#sync`, action: current ? "Review return windows" : "Open license sync" })
  }
  // Report only problems known at read time. A tab growing old cannot tell whether another sync succeeded.
  const failed = state === "failed"
  const off = sync.licensesSyncEnabled === false
  const dated = last && Date.parse(last) <= read
  // A customer cannot act on a sync that never ran. A failed one must not look like an empty inventory.
  if (sync.syncPaused || (!partnerAdmin && !last && !failed)) return items
  const firstSyncPrompt = !last && scope?.firstSyncHandled
  if (failed || (off ? sync.hasSubscriptions : !firstSyncPrompt && (state !== "current" || returnWindows?.syncNeeded))) {
    const cause = !partnerAdmin ? dated ? " The figures can be out of date." : " Subscriptions may be missing here."
      : failed ? " The latest attempt failed. Sync licenses to check seats and renewals."
      : off ? " The automatic sync is turned off."
      : !dated ? " Sync licenses to check seats and renewals."
      : " No automatic sync has succeeded since. Sync now, or check background jobs in Settings."
    const windowNote = unchecked ? ` Sync needed to check up to ${windowCount(unchecked)}.` : ""
    // Before dated alerts, a read over 48 hours old grouped possible windows into the sync.
    // Keep that preference key for existing silences. Auto-sync off never had the suffix.
    const windowsKey = !off && (unchecked || (closing.length && read - at > 48 * 3_600_000))
    add("sync", { id: `sync:${failed ? "failed" : off ? "off" : "old"}:${last ?? ""}${windowsKey ? ":windows" : ""}`, state: failed ? "error" : "attention",
      text: (dated ? `Licenses were last synced on ${overviewDate(last)}.` : "License inventory not checked.") + cause + windowNote,
      href: partnerAdmin ? `${links.customer}#sync` : links.subscriptions, action: partnerAdmin ? "Open license sync" : "Open subscriptions" })
  }
  return items
}

/** The order of Overview: errors, return windows by deadline, requests, other alerts, then those with a date. */
export function attentionOrder(left: AttentionItem, right: AttentionItem) {
  const rank = (item: AttentionItem) => item.state === "error" ? 0 : item.live?.kind === "window" ? 0.5
    : /:(access|requests|to-order|renewal-review|renewal-due):/.test(item.id) ? 1 : item.due ? 3 : 2
  const deadline = (item: AttentionItem) => item.until ? Date.parse(item.until) : Infinity
  return rank(left) - rank(right) || (left.due ?? "").localeCompare(right.due ?? "") || (deadline(left) === deadline(right) ? 0 : deadline(left) < deadline(right) ? -1 : 1)
}

/** Group after silencing so the most urgent remaining alert determines each customer's place.
 * Customer names need not be unique. Global alerts have no customer prefix. */
export function attentionGroups(items: readonly AttentionItem[]) {
  const groups = new Map<string, { key: string; name: string; items: AttentionItem[] }>()
  for (const item of [...items].sort(attentionOrder)) {
    const key = item.customer ? item.id.split(":", 1)[0] : ""
    let group = groups.get(key)
    if (!group) {
      group = { key, name: item.customer ?? "Workspace", items: [] }
      groups.set(key, group)
    }
    group.items.push(item)
  }
  return [...groups.values()]
}

/** Refresh the date labels and deadlines while retaining each independent condition. */
export function liveAttention(items: AttentionItem[], now: number): AttentionItem[] {
  const seen = new Set<string>()
  let reload = false
  const rebuilt: AttentionItem[] = []
  for (const item of items) {
    if (!item.live) {
      rebuilt.push(item)
      continue
    }
    const { kind, facts } = item.live
    const scope = facts.scope ?? (item.customer ? { idPrefix: item.id.split(":", 1)[0] + ":", customer: item.customer } : undefined)
    const key = scope?.idPrefix ?? ""
    if (!seen.has(key)) {
      rebuilt.push(...licenseAlerts({ ...facts, scope }, now))
      if (inventoryState(facts, Date.parse(facts.readAt)) === "current" && inventoryState(facts, now) === "stale") reload = true
      seen.add(key)
    }
    if (kind === "request" || kind === "inventory") {
      const filter = dueFilters.find(name => item.id.startsWith(`${key}${name}:`))
      rebuilt.push({ ...item, ...(filter && { text: dueText(filter, facts, now) }), inventoryNote: inventoryNote(facts, now) })
    }
  }
  // An empty relative URL reloads this exact page, including its scope and filters.
  if (reload) rebuilt.push({ id: "inventory-page-outdated", state: "attention", transient: true, href: "",
    text: "This page is out of date. Reload it to check the latest license inventory.", action: "Reload page" })
  return rebuilt.sort(attentionOrder)
}

export function windowChanges(items: AttentionItem[]) {
  const facts = new Set(items.flatMap(item => item.live ? [item.live.facts] : []))
  return [...facts].flatMap(({ returnWindows, sync, due }) => {
    const synced = Date.parse(sync.licensesLastSyncSuccessAt ?? "")
    return [...(returnWindows?.closing ?? []).map(window => Date.parse(window.until)), synced + inventoryFreshness + 1,
      ...(due?.termEnds ?? []).flatMap(term => [term, seenTermOf(term.subscriptionId)].map(answer => Date.parse(answer?.expiresAt ?? "")))]
      .filter(Number.isFinite)
  })
}

export function staleSync(sync?: Partial<LicenseSync> | null, readAt?: string) {
  const now = readAt ? Date.parse(readAt) : Date.now()
  const at = Date.parse(sync?.licensesLastSyncSuccessAt ?? "")
  return !Number.isFinite(at) || at > now || now - at > inventoryFreshness
}

const status = (value?: string | null) => value?.trim().toLowerCase() ?? ""

/** Overview supplies live facts, other pages supply the stored summary. Count one row per condition. */
export function buildAttention({ status: customerStatus, moduleError, licenses, azureRequests, devices }: Facts, links: Links, partnerAdmin = false, readAt?: string,
  /** Lists of several customers add the customer to the ids and the alerts. */ scope?: { idPrefix: string; customer?: string; firstSyncHandled?: boolean }): AttentionItem[] {
  const items: AttentionItem[] = []
  const issue = (id: string, text: string, href: string, action: string, state: AttentionItem["state"] = "attention", transient?: true) =>
    items.push({ id, text, href, action, state, ...(transient && { transient }) })
  const time = (value?: string | null) => value ? Date.parse(value) : ""

  const inactive = Boolean(customerStatus) && status(customerStatus) !== "active"
  if (inactive)
    issue(`status:${status(customerStatus)}`, `This customer is ${status(customerStatus).replaceAll("_", " ")}. Its users cannot sign in.`,
      partnerAdmin ? links.customer : links.overview, partnerAdmin ? "Review customer" : "Open Overview")
  if (moduleError) issue("access", "Module access could not be loaded. Check access again on Overview.", links.overview, "Open Overview", "error", true)
  const requests = inactive ? null : licenses ?? azureRequests
  if (requests) {
    const { waiting, toOrder, newestWaitingAt, newestApprovedAt } = requests
    const href = links.orders
    if (waiting == null) issue("requests-unavailable", "Requests could not be loaded. Open the request list to try again.", href, "Open requests", "error", true)
    else if (waiting) issue(`requests:${waiting}:${time(newestWaitingAt)}`, `${waiting} ${waiting === 1 ? "request is" : "requests are"} waiting for approval.`, href, "Review requests")
    const differences = partnerAdmin && requests.differingRequestIds
    if (differences && differences.length) {
      const ids = [...differences].sort()
      const link = `${href}${href.includes("?") ? "&" : "?"}status=executed`
      const at = requests.oldestDifferenceAt
      const checked = at && Date.parse(at) <= Date.parse(readAt ?? "") ? `${ids.length > 1 ? "Oldest check" : "Checked"} on ${when(at)}.` : "Check time unknown."
      issue(`verification:${ids.join()}`, `${ids.length} completed ${ids.length === 1 ? "request" : "requests"} differed from Partner Center at the last check. ${checked}`,
        ids.length === 1 ? `${link}&requestId=${encodeURIComponent(ids[0])}` : link, "Check completed requests")
    }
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
    const windows = partnerAdmin && !inactive && licenses.returnWindows
      && Number.isInteger(licenses.returnWindows.count) && licenses.returnWindows.count > 0 ? licenses.returnWindows : null
    const facts: LiveLicenses = { readAt: readAt ?? licenses.returnWindows?.readAt ?? new Date().toISOString(), returnWindows: windows,
      sync: { inventoryState: licenses.inventoryState, licensesSyncEnabled: licenses.licensesSyncEnabled, licensesLastSyncSuccessAt: licenses.licensesLastSyncSuccessAt,
        licensesLastSyncStatus: licenses.licensesLastSyncStatus, syncPaused: licenses.syncPaused, hasSubscriptions: licenses.hasSubscriptions },
      partnerAdmin, inactive, links, scope }
    const now = Date.parse(facts.readAt)
    const { suspended, suspendedIds, names } = licenses
    if (suspended == null) issue("subscriptions-unavailable", "Subscriptions could not be loaded. Try again in Licenses.", links.subscriptions, "Open subscriptions", "error", true)
    else if (suspended) {
      const products = names?.length ? ` (${names.join(", ")}${suspended > names.length ? ` and ${suspended - names.length} more` : ""})` : ""
      issue(`suspended:${suspended}:${[...suspendedIds ?? []].sort().join()}`, `${suspended} ${suspended === 1 ? "subscription is" : "subscriptions are"} suspended${products}.`,
        `${links.subscriptions}&status=suspended`, "Review suspended subscriptions")
    }
    facts.due = { endingKeys: licenses.endingKeys, renewingKeys: licenses.renewingKeys, termEnds: licenses.termEnds }
    for (const filter of dueFilters) {
      const keys = filter === "ending" ? licenses.endingKeys : licenses.renewingKeys
      if (inactive || !keys?.length) continue
      items.push({ id: `${filter}:${keys.length}:${[...keys].sort().join()}`, text: dueText(filter, facts, now),
        href: `${links.subscriptions}&renewal=${filter}`, action: "Review subscriptions", state: "attention",
        due: keys.map(key => key.slice(-10)).sort()[0] })
    }
    for (const item of items) {
      const kind = /^(renewal-|verification:)/.test(item.id) ? "request" : /^(suspended|ending|renewing):/.test(item.id) ? "inventory" : null
      if (!kind) continue
      item.live = { kind, facts }
      item.inventoryNote = inventoryNote(facts, now)
      item.id = (scope?.idPrefix ?? "") + item.id
      if (scope?.customer) item.customer = scope.customer
    }
    items.push(...licenseAlerts(facts, now))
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

export function accessAttention(customer: { id: string; name: string; oldestPendingAt?: string | null; signInUnavailable?: boolean; formerGuestsOnly?: boolean }, scope: NavigationInput, readAt?: string): AttentionItem[] {
  if (scope.variant !== "admin" || !scope.roles.includes("Partner.Admin")) return []
  const issues: AttentionItem[] = customer.signInUnavailable ? [{
    id: customer.id + ":customer-app", state: "error", customer: customer.name,
    text: "Customer sign-in is on but STYRIMP - Customer Portal is missing or unreadable.",
    action: "Check app registration", href: buildLinks(scope).customerSignIn,
  }] : []
  if (customer.formerGuestsOnly) issues.push({
    id: customer.id + ":former-guests", state: "attention", customer: customer.name,
    text: "Guest sign-in has ended. This customer needs organisation sign-in and an approved account.",
    action: "Review former guest accounts", href: buildLinks({ ...scope, customerId: customer.id }).guests,
  })
  if (!customer.oldestPendingAt) return issues
  const time = Date.parse(customer.oldestPendingAt)
  const minutes = Math.max(0, Math.floor(((readAt ? Date.parse(readAt) : Date.now()) - time) / 60000))
  const age = minutes < 1 ? "less than a minute" : minutes < 60 ? `${minutes} min` : minutes < 1440 ? `${Math.floor(minutes / 60)} h` : `${Math.floor(minutes / 1440)} d`
  return [...issues, { id: `${customer.id}:access:${time}`, state: "attention", action: "Review access requests",
    customer: customer.name, text: `Oldest access request received ${age} ago.`,
    href: buildLinks({ ...scope, customerId: customer.id }).accessRequests }]
}

export function storedAttention(data: { readAt: string; staffCheckRequired?: boolean; accessPaused?: boolean | null; updateVersion?: string | null; customers: (Facts & { id: string; name: string; oldestPendingAt?: string | null; signInUnavailable?: boolean; formerGuestsOnly?: boolean })[] }, scope: NavigationInput, firstSyncHandled = false): AttentionSnapshot {
  if (!Number.isFinite(Date.parse(data.readAt)) || !Array.isArray(data.customers) ||
      (scope.customerId && (data.customers.length !== 1 || data.customers[0].id !== scope.customerId)) ||
      (scope.variant === "customer" && !scope.customerId)) throw new Error("Invalid alert scope.")
  let missingInventory = false
  const admin = scope.variant === "admin" && scope.roles.includes("Partner.Admin")
  const items = data.customers.flatMap((customer): AttentionItem[] => {
    if (!customer.id || !customer.name || !customer.status || customer.devices === undefined || customer.licenses === undefined ||
        (customer.licenses && (typeof customer.licenses.hasSubscriptions !== "boolean" || typeof customer.licenses.licensesSyncEnabled !== "boolean")))
      throw new Error("Incomplete alert data.")
    if (customer.devices && !customer.devices.syncedAt) missingInventory = true
    const links = buildLinks({ ...scope, customerId: customer.id })
    const visible = scope.variant === "admin" && !admin ? { status: customer.status, devices: customer.devices, licenses: null } : customer
    const items = buildAttention(visible, links, admin, data.readAt, { idPrefix: `${customer.id}:`, customer: customer.name, firstSyncHandled })
      .map((item) => item.live ? item : { ...item, id: `${customer.id}:${item.id}`, customer: customer.name })
    return [...items, ...accessAttention(customer, scope, data.readAt)]
  })
  if (data.staffCheckRequired && admin)
    items.push({ id: "staff-check", state: "attention", transient: true, text: "Sign in again to confirm staff membership.", href: buildLinks(scope).clientSecrets, action: "Open app registrations" })
  if (data.accessPaused !== undefined && data.accessPaused !== false && admin) items.unshift(recoveryAttention(buildLinks(scope), data.accessPaused))
  if (data.updateVersion && admin) items.push(updateAttention(data.updateVersion, buildLinks(scope)))
  return { items, readAt: data.readAt, stored: true, missingInventory }
}
