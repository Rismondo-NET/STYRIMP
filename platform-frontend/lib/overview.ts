import { matchesRenewal, termKey } from "./subscription-dates.ts"
import { buildAttention, overviewDate, staleSync, recoveryAttention, updateAttention, type AttentionItem, type AttentionLicenses, type LicenseSync, type ReturnWindows } from "./overview-attention.ts"
import { findCatalogOfferByAction, isAzurePlanSubscription } from "../components/licenses/catalog.ts"
import type { OverviewDevices } from "../types/autopilot"
import type { LicenseCommerceActionSummary, LicenseSubscriptionSummaryItem } from "../types/customers"
import { activeSubscriptions, awaitsApproval, isApprovedRequest, isOpenLicenseRequest, registrationHealth } from "./dashboard-data.ts"
import { renewalDay, renewalFacts } from "./renewal-requests.ts"

export type Result<T> = { data: T | null; error: string | null }
/** ok is only used for data that was loaded completely and needs nobody. */
export type State = "ok" | "attention" | "error" | "neutral"
export type OverviewLinks = { overview: string; customer: string; licenses: string; subscriptions: string; orders: string; azure: string; billing: string; devices: string; registerDevice: string; updates: string; recovery: string }

export { overviewDate, type LicenseSync }

export type OverviewInput = {
  audience: "customer" | "partner"
  licensesEnabled: boolean
  azureEnabled?: boolean
  partnerAdmin?: boolean
  moduleSettings?: string
  disabledModules?: string[]
  autopilotEnabled?: boolean
  billingEnabled?: boolean
  pricesEnabled?: boolean
  invoices?: boolean
  licenseBilling?: boolean
  azureBilling?: boolean
  /** The shell shows Change requests. Not used for the figures. */
  changesEnabled?: boolean
  /** Areas the role includes. An area outside it is left out, not reported as turned off. */
  views?: { licenses: boolean; devices: boolean }
  canRequest: boolean
  /** False when the customer may only look at licenses. */
  canOrder: boolean
  canRegisterDevices: boolean
  accessPaused?: boolean | null
  updateVersion?: string | null
  customerStatus?: string | null
  licenseSync?: LicenseSync | null
  alertLicenses?: AttentionLicenses | null
  /** Return windows of this customer. Only partner administrators receive them, from the scoped alert summary. */
  returnWindows?: ReturnWindows | null
  readAt?: string
  /** The customer whose alerts these are. License alerts carry it in their id. */
  scopeId?: string | null
  devices: Result<OverviewDevices>
  subscriptions: Result<LicenseSubscriptionSummaryItem[]>
  requests: Result<LicenseCommerceActionSummary[]>
  moduleError?: string | null
  links: OverviewLinks
}

export type Overview = {
  show: { services: boolean; activity: boolean }
  standing: { topic: string; headline: string; proof: string; state: State; href?: string }[]
  attention: AttentionItem[]
  services: { id: string; name: string; amount: string }[]
  servicesEmpty: string
  /** When the license figures were read from Microsoft. */
  licensesAsOf: string | null
  activity: { id: string; text: string; state: State; at: string }[]
  activityEmpty: string
  actions: { label: string; href: string }[]
}

const count = (value: number, one: string, many = `${one}s`) => `${value} ${value === 1 ? one : many}`
const newest = (times: string[]) => times.reduce<string | null>((latest, time) => !latest || Date.parse(time) > Date.parse(latest) ? time : latest, null)
const status = (value?: string | null) => value?.trim().toLowerCase() ?? ""
/** Billed by use, so its quantity is not a number of seats. Products such as "Azure Active Directory Premium" have seats. */
const isAzureUsage = (item: LicenseSubscriptionSummaryItem) => /^(microsoft azure|azure subscription)\b/i.test(item.friendlyName?.trim() ?? "")


function describeRequest(item: LicenseCommerceActionSummary, subscriptions: LicenseSubscriptionSummaryItem[]) {
  const subscription = subscriptions.find((entry) => entry.partnerCenterSubscriptionId === item.partnerCenterSubscriptionId)
  const at = item.renewal ? ` at renewal on ${renewalDay(item.renewal.date)}` : ""
  const name = (item.azureSubscription && item.targetAzureSubscriptionName) || subscription?.friendlyName || item.productTitle || findCatalogOfferByAction(item)?.title || item.targetSkuId || item.targetOfferId || "a subscription"
  switch (item.actionType) {
    case "buy": return item.requestedQuantity ? `Order for ${count(item.requestedQuantity, "seat")} of ${name}` : `Order for ${name}`
    case "change_quantity": return (item.requestedQuantity ? `Change of ${name} to ${count(item.requestedQuantity, "seat")}` : `Seat change of ${name}`) + at
    case "cancel": return `Cancellation of ${name}${at}`
    case "suspend": return `Suspension of ${name}`
    case "reactivate": return `Reactivation of ${name}`
    case "azure_subscription_create": return item.targetAzureSubscriptionName ? `Azure subscription ${item.targetAzureSubscriptionName}` : "New Azure subscription"
    case "azure_plan_create": return "Azure Plan"
    default: return `Request for ${name}`
  }
}

function requestOutcome(item: LicenseCommerceActionSummary): { words: string; state: State } {
  const value = status(item.status)
  if (awaitsApproval(item)) return { words: "is waiting for approval", state: "attention" }
  if (value === "approved" || value === "renewal_approved") return { words: "was approved", state: "neutral" }
  if (value === "failed" || value === "error") return { words: "failed", state: "error" }
  if (value === "rejected") return { words: "was rejected", state: "neutral" }
  if (value === "cancelled" || value === "canceled") return { words: "was withdrawn", state: "neutral" }
  // completed_locally closes the request here. It says nothing about Microsoft.
  if (value === "completed_locally") return { words: "was closed", state: "ok" }
  if (!isOpenLicenseRequest(item)) return { words: "was completed", state: "ok" }
  return { words: "was requested", state: "neutral" }
}

function buildActivity(input: OverviewInput) {
  const subscriptions = input.subscriptions.data ?? []
  const requests = (input.licensesEnabled || input.azureEnabled ? input.requests.data ?? [] : []).map((item) => {
    const outcome = requestOutcome(item)
    return { id: item.id, text: `${describeRequest(item, subscriptions)} ${outcome.words}`, state: outcome.state, at: item.executedAt || item.decidedAt || item.updatedAt || item.createdAt }
  })
  // One upload of many devices is one thing that happened.
  const uploads = new Map<string, { serial: string; group: string; total: number; at: string }>()
  for (const device of input.devices.data?.items ?? []) {
    if (!device.uploadedDate || !Number.isFinite(Date.parse(device.uploadedDate))) continue
    const key = `${device.deviceGroupId} ${device.uploadedDate.slice(0, 16)}`
    const upload = uploads.get(key)
    if (upload) upload.total += 1
    else uploads.set(key, { serial: device.serialNumber, group: device.deviceGroupName, total: 1, at: device.uploadedDate })
  }
  const devices = [...uploads].map(([id, upload]) => ({
    id, state: "ok" as const, at: upload.at,
    text: upload.total > 1 ? `${upload.total} devices were added to ${upload.group}` : `Device ${upload.serial || "without serial number"} was added to ${upload.group}`,
  }))
  return [...requests, ...devices].filter((item) => Number.isFinite(Date.parse(item.at)))
    .sort((a, b) => Date.parse(b.at) - Date.parse(a.at)).slice(0, 6)
}

export function buildOverview(input: OverviewInput): Overview {
  const { links, views = { licenses: true, devices: true } } = input
  // A role without devices never reads or reports them, even when the module list could not be loaded.
  const autopilotEnabled = (input.autopilotEnabled ?? true) && views.devices
  const partner = input.audience === "partner"
  const licensesEnabled = views.licenses && (partner || input.licensesEnabled)
  const azureEnabled = views.licenses && (partner || input.azureEnabled)
  const devices = autopilotEnabled && input.devices.data?.syncedAt !== null ? input.devices.data : null
  const savedAt = [...new Set(devices?.items.flatMap((device) => device.snapshotSyncedAt ? [overviewDate(device.snapshotSyncedAt)] : []) ?? [])]
  // The server also sends a message with a complete, empty inventory, so the message alone means nothing here.
  const partialDevices = Boolean(devices && (devices.hasMore || devices.unavailableDeviceGroups?.length || savedAt.length || input.devices.error))
  const unidentified = devices?.items.filter((device) => !device.hardwareHashPresent && !device.productKeyPresent && !(device.serialNumber && device.manufacturer && device.model)).length ?? 0

  const subscriptions = licensesEnabled ? input.subscriptions.data : null
  const all = azureEnabled ? subscriptions : subscriptions?.filter(item => !isAzurePlanSubscription(item) && !isAzureUsage(item)) ?? null
  const requests = azureEnabled ? input.requests.data : input.requests.data?.filter(item =>
    !item.azureSubscription && item.actionType !== "azure_plan_create" && item.actionType !== "azure_subscription_create") ?? null
  const active = activeSubscriptions(all ?? [])
  const seated = active.filter((item) => !isAzurePlanSubscription(item) && !isAzureUsage(item))
  const azureUsage = active.filter((item) => !isAzurePlanSubscription(item) && isAzureUsage(item))
  const counted = seated.filter((item) => item.quantity != null)
  const unknownSeats = seated.length - counted.length
  const seats = counted.reduce((sum, item) => sum + (item.quantity ?? 0), 0)
  const plan = active.some(isAzurePlanSubscription)
  const suspended = (all ?? []).filter((item) => status(item.status) === "suspended")
  const planSuspended = !plan && suspended.some(isAzurePlanSubscription)
  const suspendedSeated = suspended.filter((item) => !isAzurePlanSubscription(item)).length

  const inactive = Boolean(input.customerStatus) && status(input.customerStatus) !== "active"
  // An unknown module list hides nothing.
  const sync = input.licenseSync && { ...input.licenseSync, syncPaused: inactive || (!input.licensesEnabled && !input.moduleError) }
  const syncedAt = sync?.licensesLastSyncSuccessAt
  const syncOff = sync?.licensesSyncEnabled === false
  const dated = syncedAt && Date.parse(syncedAt) <= (input.readAt ? Date.parse(input.readAt) : Date.now())
  const neverSynced = Boolean(all && !all.length && !dated)
  // A recent manual success is current even if the next automatic read is off.
  const current = !staleSync(sync, input.readAt) && status(sync?.licensesLastSyncStatus) === "success"
  const inOrder = current && !syncOff && !sync?.syncPaused

  // The API answers no requests for an inactive customer.
  const requestsEnabled = !inactive && (licensesEnabled || Boolean(azureEnabled))
  const partnerAdmin = partner && Boolean(input.partnerAdmin)
  const orders = links.orders
  const open = (requestsEnabled ? requests ?? [] : []).filter(isOpenLicenseRequest)
  const waiting = open.filter(awaitsApproval).length
  const approved = partner ? open.filter(isApprovedRequest).length : 0
  // An approved request at renewal waits for its date. The renewal alerts speak for it, so it is not "to order".
  const toOrder = partnerAdmin ? open.filter(item => status(item.status) === "approved").length : 0
  const differing = partnerAdmin ? requests?.filter(row => row.status === "executed" && row.verification?.state === "differs") : undefined
  const differenceDates = differing?.map(row => Date.parse(row.verification?.readAt ?? "")) ?? []
  const oldest = differenceDates.reduce((earliest, value) => Math.min(earliest, value), Infinity)
  const requestCounts = { waiting: inactive ? 0 : input.requests.data && !input.requests.error ? waiting : null,
    toOrder, approved,
    newestWaitingAt: newest(open.filter(awaitsApproval).map(item => item.createdAt)),
    newestApprovedAt: newest(open.filter(item => status(item.status) === "approved").map(item => item.updatedAt)),
    ...(partnerAdmin && !inactive && {
      differingRequestIds: differing?.map(row => row.id),
      oldestDifferenceAt: Number.isFinite(oldest) ? new Date(oldest).toISOString() : null,
      renewals: renewalFacts(open, input.readAt ? Date.parse(input.readAt) : Date.now()),
    }) }

  const off = (module: string, ...keys: string[]) => {
    const local = keys.some(key => input.disabledModules?.includes(key))
    return {
      headline: "Not enabled", state: "neutral" as const, href: local ? input.moduleSettings : undefined,
      proof: partner ? `Turn on ${module} for this customer` : !local ? "Ask your partner"
        : input.moduleSettings ? "Check Portal modules" : "Ask your organisation’s administrator",
    }
  }
  const unavailable = { headline: "Unavailable", proof: "Could not be loaded", state: "error" as const }
  const licensesOff = input.moduleError ? unavailable : off("Licenses", "licenses")
  const unsynced = { headline: "Not synced yet", proof: partner ? "Open Licenses to run the first sync" : "Your partner has not synced licenses yet", state: "neutral" as const, href: links.subscriptions }
  const inventoryDate = !dated || !syncedAt ? "Inventory not checked."
    : current ? `Synced ${overviewDate(syncedAt)} Vienna time.` : `Based on data from ${overviewDate(syncedAt)} Vienna time, not confirmed since.`
  const schedule = sync?.syncPaused ? " Automatic sync is paused." : syncOff ? " Auto-sync is off." : ""
  const topics: Overview["standing"] = [
    { topic: "Licenses", ...(!licensesEnabled || (neverSynced && !input.licensesEnabled) ? licensesOff : !all ? { ...unavailable, href: links.subscriptions } : neverSynced ? unsynced : {
      headline: seated.length && !counted.length ? "Seats unavailable" : `${unknownSeats ? "At least " : ""}${count(seats, "seat")}`, href: links.subscriptions,
      proof: [`in ${count(seated.length, "active subscription")}`, suspendedSeated ? `${suspendedSeated} suspended` : "", unknownSeats ? `${unknownSeats} without a seat count` : ""].filter(Boolean).join(", ")
        + (partnerAdmin ? `. ${inventoryDate}${schedule}` : ""),
      state: suspendedSeated && current ? "attention" as const : seated.length && !unknownSeats && inOrder ? "ok" as const : "neutral" as const,
    }) },
    // Subscriptions below the plan are not read yet, so their number is unknown and never shown as zero.
    { topic: "Azure", ...(!azureEnabled || (neverSynced && !input.azureEnabled) ? input.moduleError ? unavailable : off("Azure", "azure") : !licensesEnabled ? {
      headline: "Azure subscriptions", href: links.azure, proof: "Open the plan inventory", state: "neutral" as const,
    } : !all ? { ...unavailable, href: links.subscriptions } : neverSynced ? unsynced : {
      headline: plan ? "Azure Plan active" : planSuspended ? "Azure Plan suspended" : "No Azure Plan", href: links.azure,
      proof: plan || planSuspended ? "View subscriptions" : "None in the last sync",
      state: planSuspended ? "attention" as const : plan && inOrder ? "ok" as const : "neutral" as const,
    }) },
    { topic: "Autopilot", ...(!autopilotEnabled ? off("Autopilot", "autopilot") : !devices ? { ...unavailable, href: links.devices } : {
      headline: partialDevices ? `${count(devices.items.length, "device")} loaded` : count(devices.totalCount, "registered device"), href: links.devices,
      proof: partialDevices ? "The inventory is incomplete" : !devices.items.length ? "No devices yet" : unidentified ? `${unidentified} without a returned identity` : registrationHealth(devices).split(" · ").at(-1)!.replace(/^./, (first) => first.toUpperCase()),
      state: partialDevices || unidentified ? "attention" as const : devices.items.length ? "ok" as const : "neutral" as const,
    }) },
    { topic: "Orders", ...(inactive ? { headline: "Unavailable", proof: "This customer is not active", state: "neutral" as const } : !requestsEnabled ? input.moduleError ? unavailable : off("Orders", "licenses", "azure") : !input.requests.data ? { ...unavailable, href: orders } : {
      headline: open.length ? `${open.length} open` : "None open", href: orders,
      proof: [waiting && `${waiting} waiting for approval`, approved && `${approved} approved`].filter(Boolean).join(", ") ||
        (open.length ? "Recorded locally" : "No request is waiting"),
      state: waiting || approved ? "attention" as const : open.length ? "neutral" as const : "ok" as const,
    }) },
  ]

  const standing = topics.filter((item) => item.topic === "Autopilot" ? views.devices : views.licenses)
  if (!standing.length) standing.push({ topic: "Billing", ...(input.billingEnabled
    ? { headline: "Open Billing", href: links.billing, proof: input.invoices && !input.licenseBilling && !input.azureBilling
        ? "Invoices and open balances" : "Estimated recurring charges", state: "neutral" as const }
    : input.moduleError ? unavailable : off("Billing", "costs", "azure-costs", "invoices")) })

  const now = input.readAt ? Date.parse(input.readAt) : Date.now()
  const dueKeys = (filter: "ending" | "renewing") => inactive || input.subscriptions.error ? [] :
    active.filter(item => matchesRenewal(item, filter, now)).map(termKey)
  // The scoped alert and the subscription list can come from different reads. Match names by ID.
  const alertIds = partnerAdmin && input.alertLicenses ? new Set(input.alertLicenses.suspendedIds) : null
  const names = suspended.filter(item => !alertIds || alertIds.has(item.partnerCenterSubscriptionId))
    .slice(0, 2).map(item => item.friendlyName || item.skuPartNumber || "unnamed")
  const attention = buildAttention({
    status: input.customerStatus, moduleError: input.moduleError,
    licenses: !licensesEnabled ? null : partnerAdmin && input.alertLicenses ? { ...input.alertLicenses, names } : {
      ...sync, hasSubscriptions: Boolean(all?.length),
      suspended: all && !input.subscriptions.error ? suspended.length : null,
      endingKeys: dueKeys("ending"), renewingKeys: dueKeys("renewing"), returnWindows: input.returnWindows,
      suspendedIds: suspended.map((item) => item.partnerCenterSubscriptionId),
      names,
      ...requestCounts,
    },
    azureRequests: !licensesEnabled && azureEnabled ? requestCounts : null,
    devices: autopilotEnabled ? { unidentified: devices ? unidentified : null, syncedAt: devices?.syncedAt, partial: partialDevices, savedAt } : null,
  }, links, partnerAdmin, input.readAt, input.scopeId ? { idPrefix: `${input.scopeId}:` } : undefined)
  if (partnerAdmin && input.alertLicenses === null) attention.push({ id: "alerts-unavailable", state: "error", transient: true,
    text: "License and request alerts could not be loaded. Reload Overview to try again.", href: links.overview, action: "Reload Overview" })
  if (partnerAdmin && input.accessPaused !== undefined && input.accessPaused !== false) attention.unshift(recoveryAttention(links, input.accessPaused))
  if (partner && input.updateVersion) attention.push(updateAttention(input.updateVersion, links))

  // An empty list only means "nothing yet" when everything that feeds it was loaded.
  const activityMissing = [requestsEnabled ? !input.requests.data : Boolean(input.moduleError), autopilotEnabled && (!devices || partialDevices)]
  const activitySources = [requestsEnabled || Boolean(input.moduleError), autopilotEnabled]

  return {
    show: { services: views.licenses, activity: views.licenses || views.devices },
    standing, attention,
    services: [
      ...seated.slice(0, 5).map((item) => ({ id: item.id, name: item.friendlyName || item.skuPartNumber || "Unnamed subscription", amount: item.quantity == null ? "Seats not returned" : count(item.quantity, "seat") })),
      ...(plan ? [{ id: "azure", name: "Azure Plan", amount: "Active" }] : []),
      ...azureUsage.slice(0, 3).map((item) => ({ id: item.id, name: item.friendlyName!, amount: "Active" })),
    ],
    servicesEmpty: input.moduleError ? "Module access could not be loaded, so services are not shown."
      : !licensesEnabled ? "Licenses are not enabled, so no services are shown."
      : !all ? "Subscriptions could not be loaded."
      : neverSynced ? "Subscriptions have not been synced yet." : "No active subscriptions in the last sync.",
    licensesAsOf: licensesEnabled && dated && syncedAt ? overviewDate(syncedAt) : null,
    activity: buildActivity({ ...input, licensesEnabled, azureEnabled, requests: { ...input.requests, data: requests }, subscriptions: { ...input.subscriptions, data: all }, devices: { ...input.devices, data: devices } }),
    activityEmpty: !activitySources.some(Boolean) ? "No module is enabled, so no activity is shown."
      : activitySources.every((used, index) => !used || activityMissing[index]) ? "Recent activity could not be loaded."
      : activityMissing.some(Boolean) ? "Some activity could not be loaded. The rest is empty."
      : !views.licenses ? "No device registrations yet." : !views.devices ? "No orders yet." : "No orders or device registrations yet.",
    actions: [
      ...(input.canOrder && input.licensesEnabled && views.licenses ? [{ label: "Order licenses", href: links.licenses }] : []),
      ...(input.canOrder && input.azureEnabled && plan ? [{ label: "Request Azure subscription", href: links.azure }] : []),
      ...(input.canRequest && autopilotEnabled && input.canRegisterDevices ? [{ label: "Register Autopilot device", href: links.registerDevice }] : []),
    ],
  }
}
