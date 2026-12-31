import { termDayOf } from "@/lib/reducible-seats"
import { buildDraftFromCatalog, priceKey, selectedTerm, type CatalogTerm, type LicenseCatalog } from "./catalog"
import type { PreviewPrices } from "./useOfferPrices"
import { favouriteKey, type FavouriteRef, type FavouriteTransport } from "./favourites"
import type { LicenseBasketDraft } from "@/components/licenses/LicenseWorkbench"
import type { CustomerListItem, LicenseCommerceActionSummary, LicenseSubscriptionSummaryItem } from "@/types/customers"
import type { MeResponse } from "@/types/modules"

function iso(offsetHours: number) {
  return new Date(Date.UTC(2026, 3, 20, 18 + offsetHours, 0, 0)).toISOString()
}

export function resolvePreviewMode(value?: string | null) {
  if (value === "view_only" || value === "approval_required" || value === "self_service") {
    return value
  }

  return "approval_required"
}

export function buildPreviewMe(audience: "customer" | "admin", mode: string): MeResponse {
  return {
    userId: audience === "customer" ? "user-preview-customer" : "user-preview-admin",
    customerId: "cust-1",
    oid: audience === "customer" ? "preview-customer-oid" : "preview-admin-oid",
    homeTenantId: "00000000-0000-0000-0000-000000000001",
    displayName: audience === "customer" ? "Ava Richter" : "Robin Admin",
    email: audience === "customer" ? "ava.richter@contoso.example" : "robin@partner.example",
    roles: audience === "customer" ? ["Customer.Admin"] : ["Partner.Admin"],
    customer: {
      id: "cust-1",
      name: "Contoso Manufacturing",
      tenantId: "00000000-0000-0000-0000-000000000001",
      status: "active",
      licensesSyncEnabled: true,
      licensesLastSyncAttemptAt: iso(-1),
      licensesLastSyncSuccessAt: iso(-2),
      licensesLastSyncStatus: "success",
      licensesLastSyncError: null,
      licensesCommerceMode: mode,
    },
  }
}

export const previewSubscriptions: LicenseSubscriptionSummaryItem[] = [
  {
    id: "sub-business-premium",
    partnerCenterSubscriptionId: "pc-sub-business-premium",
    friendlyName: "Microsoft 365 Business Premium",
    skuPartNumber: "MICROSOFT_365_BUSINESS_PREMIUM",
    offerId: "CFQ7TTC0LH18",
    quantity: 68,
    status: "active",
    termDuration: "P1Y",
    billingCycle: "monthly",
    termEnd: iso(24 * 19),
    cancellationAllowedUntilDate: iso(-6),
    autoRenewEnabled: true,
    renewalRequest: { possible: true, date: "2026-05-09", reason: null },
    isAzurePlan: false,
    lastSeenAt: iso(-3),
  },
  {
    id: "sub-e3",
    partnerCenterSubscriptionId: "pc-sub-e3",
    friendlyName: "Microsoft 365 E3",
    skuPartNumber: "MICROSOFT_365_E3",
    offerId: "CFQ7TTC0LFLZ",
    quantity: 210,
    status: "active",
    termDuration: "P1Y",
    billingCycle: "annual",
    termEnd: iso(24 * 25),
    cancellationAllowedUntilDate: iso(48),
    autoRenewEnabled: false,
    renewalRequest: { possible: false, cancellationPossible: true, date: "2026-05-15", reason: "A seat reduction at renewal requires auto-renew to be on." },
    isAzurePlan: false,
    lastSeenAt: iso(-3),
  },
  {
    id: "sub-azure-plan",
    partnerCenterSubscriptionId: "pc-sub-azure-plan",
    friendlyName: "Azure Plan",
    skuPartNumber: "AZURE_PLAN",
    offerId: "AZURE_PLAN",
    quantity: 1,
    status: "active",
    termDuration: "Evergreen",
    billingCycle: "usage based",
    autoRenewEnabled: true,
    noEndDate: true,
    isAzurePlan: true,
    lastSeenAt: iso(-2),
  },
  {
    id: "sub-azure-analytics-sandbox",
    partnerCenterSubscriptionId: "pc-sub-azure-analytics-sandbox",
    friendlyName: "Azure subscription • Analytics Sandbox",
    skuPartNumber: "AZURE_SUBSCRIPTION",
    offerId: "AZURE_SUBSCRIPTION",
    quantity: 1,
    status: "active",
    termDuration: "Evergreen",
    billingCycle: "usage based",
    autoRenewEnabled: true,
    isAzurePlan: false,
    lastSeenAt: iso(-2),
  },
  {
    id: "sub-azure-finops-prod",
    partnerCenterSubscriptionId: "pc-sub-azure-finops-prod",
    friendlyName: "Azure subscription • FinOps Production",
    skuPartNumber: "AZURE_SUBSCRIPTION",
    offerId: "AZURE_SUBSCRIPTION",
    quantity: 1,
    status: "active",
    termDuration: "Evergreen",
    billingCycle: "usage based",
    autoRenewEnabled: true,
    isAzurePlan: false,
    lastSeenAt: iso(-2),
  },
  {
    id: "sub-notes",
    partnerCenterSubscriptionId: "pc-sub-notes",
    friendlyName: "Fictional Notes",
    quantity: 12,
    status: "active",
    termDuration: "P1M",
    billingCycle: "monthly",
    termEnd: iso(24 * 11),
    autoRenewEnabled: true,
    renewalRequest: { possible: true, date: "2026-05-01", reason: null },
    isAzurePlan: false,
    lastSeenAt: iso(-3),
  },
  {
    id: "sub-studio",
    partnerCenterSubscriptionId: "pc-sub-studio",
    friendlyName: "Fictional Studio",
    quantity: 8,
    status: "active",
    termDuration: "P1Y",
    billingCycle: "monthly",
    termEnd: iso(24 * 55),
    autoRenewEnabled: null,
    renewalRequest: { possible: false, date: null, reason: "Microsoft has not reported whether this subscription renews automatically." },
    isAzurePlan: false,
    lastSeenAt: iso(-3),
  },
  {
    id: "sub-defender",
    partnerCenterSubscriptionId: "pc-sub-defender-business",
    friendlyName: "Microsoft Defender for Business",
    skuPartNumber: "MICROSOFT_DEFENDER_FOR_BUSINESS",
    offerId: "DEFENDER_BUSINESS",
    quantity: 68,
    status: "suspended",
    termDuration: "P1Y",
    billingCycle: "monthly",
    autoRenewEnabled: false,
    isAzurePlan: false,
    lastSeenAt: iso(-8),
  },
  {
    id: "sub-archive",
    partnerCenterSubscriptionId: "pc-sub-archive",
    friendlyName: "Fictional Archive",
    status: "not_returned",
    isAzurePlan: false,
    lastSeenAt: iso(-48),
  },
  {
    id: "sub-teams-exploratory",
    partnerCenterSubscriptionId: "pc-sub-teams-exploratory",
    friendlyName: "Teams Exploratory",
    skuPartNumber: "TEAMS_EXPLORATORY",
    offerId: "TEAMS_EXPLORATORY",
    quantity: 40,
    status: "deleted",
    termDuration: "P1M",
    billingCycle: "monthly",
    autoRenewEnabled: false,
    isAzurePlan: false,
    lastSeenAt: iso(-72),
  },
]

/** Return windows around the fixed preview time: closing soon, later, far ahead, over, and subscriptions that give none. */
export const windowSubscriptions: LicenseSubscriptionSummaryItem[] = [
  ["window-standard", "Microsoft 365 Business Standard", "active", iso(5), 12],
  ["window-exchange", "Exchange Online (Plan 1)", "active", iso(30), 40],
  ["window-teams", "Teams Premium", "active", iso(24 * 5), 8],
  ["window-closed", "Microsoft 365 Apps for business", "active", iso(-3), 25],
  ["window-suspended", "Project Plan 3", "suspended", iso(4), 3],
  ["window-deleted", "Visio Plan 2", "deleted", iso(6), 2],
  ["window-unknown", "Defender for Business", "active", undefined, 14],
].map(([id, friendlyName, status, until, quantity]) => ({
  ...previewSubscriptions[0], id: id as string, partnerCenterSubscriptionId: `pc-${id}`, friendlyName: friendlyName as string,
  skuPartNumber: (friendlyName as string).toUpperCase().replace(/[^A-Z0-9]+/g, "_"), status: status as string, quantity: quantity as number,
  cancellationAllowedUntilDate: until as string | undefined, termEnd: iso(24 * 300),
  renewalRequest: { possible: false, date: null, reason: null },
}))

/** The return windows that the alert summary of one customer reports in the preview, read at the preview time. */
export function previewReturnWindows(state?: string | null) {
  if (state === "windows" || state === "windows-stale") return { syncNeeded: false, count: 2,
    syncedAt: state === "windows-stale" ? "2026-04-17T10:00:00Z" : "2026-04-20T17:23:00Z", readAt: "2026-04-20T18:00:00Z",
    closing: [{ id: "pc-window-standard", until: iso(5), name: "Microsoft 365 Business Standard" }, { id: "pc-window-exchange", until: iso(30), name: "Exchange Online (Plan 1)" }] }
  return null
}

/**
 * Answers of the subscription list for the window filter, with a phase that the browser check changes:
 * "fresh" lists the open windows, "failed" answers 503 and "stale" says that the sync is too old to tell.
 */
export function windowPagesPreview() {
  let phase = "fresh"
  let listening = false
  return async (path: string, init?: RequestInit) => {
    // Only the browser calls this, so the listener is added on the first read and never while the page renders on the server.
    if (!listening) {
      listening = true
      window.addEventListener("preview-window-phase", event => { phase = (event as CustomEvent<string>).detail })
    }
    await Promise.resolve()
    init?.signal?.throwIfAborted()
    performance.mark(`${path}#${phase}`)
    const { pathname } = new URL(path, location.origin)
    if (pathname.endsWith("/lookup")) return Response.json([])
    if (phase === "failed") return new Response(null, { status: 503 })
    const now = Date.UTC(2026, 3, 20, 18)
    // One window closes a few seconds after the answer, to watch a row leave the list by itself.
    const closing = { ...windowSubscriptions[0], id: "window-closing", partnerCenterSubscriptionId: "pc-window-closing", friendlyName: "Closing soon", cancellationAllowedUntilDate: "2026-04-20T18:00:06Z" }
    const open = phase === "stale" ? [] : [...windowSubscriptions, closing].filter(item => item.status === "active" && Date.parse(item.cancellationAllowedUntilDate ?? "") > now)
      .sort((a, b) => Date.parse(a.cancellationAllowedUntilDate!) - Date.parse(b.cancellationAllowedUntilDate!))
    return Response.json({ items: open, total: open.length, current: windowSubscriptions.length, counts: { all: open.length, active: open.length, suspended: 0, deleted: 0 }, nextCursor: null,
      returnWindow: phase === "stale" ? { syncNeeded: true, syncedAt: "2026-04-17T10:00:00Z", readAt: "2026-04-20T18:00:00Z" }
        : { syncNeeded: false, syncedAt: "2026-04-20T17:23:00Z", readAt: "2026-04-20T18:00:00Z" } })
  }
}

export const inventorySubscriptions = Array.from({ length: 125 }, (_, index) => ({
  ...previewSubscriptions[0],
  id: `inventory-${index}`,
  partnerCenterSubscriptionId: `subscription-${index}`,
  friendlyName: `Business Premium ${index + 1}`,
  skuPartNumber: `BUSINESS_${index + 1}`,
  quantity: index + 1,
}))

export const previewActions: LicenseCommerceActionSummary[] = [
  {
    id: "action-1",
    productTitle: "Microsoft 365 E3",
    customerId: "cust-1",
    partnerCenterSubscriptionId: "pc-sub-e3",
    actionType: "change_quantity",
    status: "approved",
    decidedAt: iso(-9),
    decidedByDisplayName: "Robin Admin",
    requestedQuantity: 240,
    requestedSeatDelta: 30,
    targetOfferId: "CFQ7TTC0LFLZ",
    targetSkuId: "MICROSOFT_365_E3",
    targetAzureSubscriptionName: null,
    confirmationNote: "Increase before the May onboarding wave.",
    failureReason: null,
    providerWriteAttempted: false,
    createdByDisplayName: "Ava Richter",
    createdByEmail: "ava.richter@contoso.example",
    createdAt: iso(-10),
    updatedAt: iso(-10),
    executedAt: null,
  },
  {
    id: "action-2",
    offerChecked: false,
    customerId: "cust-1",
    partnerCenterSubscriptionId: null,
    actionType: "buy",
    status: "pending_approval",
    productTitle: "Microsoft Teams Premium",
    termDuration: "P1Y",
    billingPlan: "Monthly",
    requestedQuantity: 30,
    requestedSeatDelta: null,
    targetOfferId: "TEAMS_PREMIUM",
    targetSkuId: "MICROSOFT_TEAMS_PREMIUM",
    targetAzureSubscriptionName: null,
    confirmationNote: "Pilot for executive assistants and customer success leads.",
    failureReason: null,
    providerWriteAttempted: false,
    createdByDisplayName: "Ava Richter",
    createdByEmail: "ava.richter@contoso.example",
    createdAt: iso(-7),
    updatedAt: iso(-7),
    executedAt: null,
  },
  {
    id: "action-3",
    customerId: "cust-1",
    partnerCenterSubscriptionId: null,
    actionType: "azure_subscription_create",
    status: "blocked_provider_writes_disabled",
    requestedQuantity: null,
    requestedSeatDelta: null,
    targetOfferId: "AZURE_SUBSCRIPTION_REQUEST",
    targetSkuId: "AZURE_SUBSCRIPTION_REQUEST",
    targetAzureSubscriptionName: "Data Lab Sandbox",
    confirmationNote: "New isolated sandbox for analytics testing.",
    failureReason: null,
    providerWriteAttempted: false,
    createdByDisplayName: "Ava Richter",
    createdByEmail: "ava.richter@contoso.example",
    createdAt: iso(-5),
    updatedAt: iso(-5),
    executedAt: null,
  },
  {
    id: "action-4",
    customerId: "cust-1",
    partnerCenterSubscriptionId: null,
    actionType: "azure_subscription_create",
    status: "executed",
    decidedAt: iso(-28),
    decidedByDisplayName: "Robin Admin",
    decisionNote: "Order confirmed in Partner Center.",
    requestedQuantity: null,
    requestedSeatDelta: null,
    targetOfferId: "AZURE_SUBSCRIPTION_REQUEST",
    targetSkuId: "AZURE_SUBSCRIPTION_REQUEST",
    targetAzureSubscriptionName: "Finance Reporting",
    confirmationNote: "Reviewed by the partner administrator.",
    failureReason: null,
    providerWriteAttempted: false,
    createdByDisplayName: "Robin Admin",
    createdByEmail: "robin@partner.example",
    createdAt: iso(-30),
    updatedAt: iso(-28),
    executedAt: iso(-28),
  },
]

/** Requests at renewal in every state the console shows. */
export const renewalActions: LicenseCommerceActionSummary[] = [
  { id: "visible-seats", customerId: "cust-1", partnerCenterSubscriptionId: "pc-sub-sketch", actionType: "change_quantity", status: "approved",
    productTitle: "Fictional Sketch", requestedQuantity: 14, decidedAt: iso(-3), decidedByDisplayName: "Robin Admin",
    createdAt: iso(-4), updatedAt: iso(-3), providerWriteAttempted: false, alreadyVisible: { observed: "14 seats", readAt: new Date(Date.now() - 3_600_000).toISOString() } },
  { id: "renewal-1", customerId: "cust-1", partnerCenterSubscriptionId: "pc-sub-business-premium", actionType: "change_quantity", status: "renewal_pending",
    productTitle: "Microsoft 365 Business Premium", requestedQuantity: 60, requestedSeatDelta: -8, targetOfferId: "CFQ7TTC0LH18", targetSkuId: "MICROSOFT_365_BUSINESS_PREMIUM",
    confirmationNote: "Eight people left the company in March.", providerWriteAttempted: false, createdByDisplayName: "Ava Richter", createdByEmail: "ava.richter@contoso.example",
    createdAt: iso(-4), updatedAt: iso(-4), renewal: { date: "2026-05-09", seats: 68, state: "waiting", reviewReason: null } },
  { id: "renewal-2", customerId: "cust-1", partnerCenterSubscriptionId: "pc-sub-notes", actionType: "cancel", status: "renewal_approved",
    productTitle: "Fictional Notes", decidedAt: iso(-20), decidedByDisplayName: "Robin Admin", providerWriteAttempted: false,
    createdByDisplayName: "Ava Richter", createdByEmail: "ava.richter@contoso.example", createdAt: iso(-30), updatedAt: iso(-20),
    renewal: { date: "2026-05-01", seats: 12, state: "due_soon", reviewReason: null } },
  { id: "renewal-3", customerId: "cust-1", partnerCenterSubscriptionId: "pc-sub-studio", actionType: "change_quantity", status: "renewal_approved",
    productTitle: "Fictional Studio", requestedQuantity: 6, requestedSeatDelta: -2, decidedAt: iso(-40), decidedByDisplayName: "Robin Admin", providerWriteAttempted: false,
    createdByDisplayName: "Robin Admin", createdByEmail: "robin@partner.example", createdAt: iso(-50), updatedAt: iso(-40),
    renewal: { date: "2026-04-20", seats: 8, state: "due", reviewReason: null } },
  { id: "renewal-4", customerId: "cust-1", partnerCenterSubscriptionId: "pc-sub-e3", actionType: "change_quantity", status: "renewal_approved",
    productTitle: "Microsoft 365 E3", requestedQuantity: 180, requestedSeatDelta: -30, decidedAt: iso(-60), decidedByDisplayName: "Robin Admin", providerWriteAttempted: false,
    createdByDisplayName: "Ava Richter", createdByEmail: "ava.richter@contoso.example", createdAt: iso(-70), updatedAt: iso(-3),
    renewal: { date: "2026-05-15", seats: 210, state: "needs_review", reviewReason: "Automatic renewal was turned off after the request was made." } },
  { id: "renewal-5", customerId: "cust-1", partnerCenterSubscriptionId: "pc-sub-defender-business", actionType: "cancel", status: "renewal_pending",
    productTitle: "Microsoft Defender for Business", providerWriteAttempted: false, createdByDisplayName: "Ava Richter", createdByEmail: "ava.richter@contoso.example",
    createdAt: iso(-90), updatedAt: iso(-2),
    renewal: { date: "2026-06-30", seats: 68, state: "needs_review", reviewReason: "The subscription is suspended since the request was made." } },
  { id: "renewal-6", customerId: "cust-1", partnerCenterSubscriptionId: "pc-sub-archive", actionType: "cancel", status: "renewal_approved",
    productTitle: "Fictional Archive", decidedAt: iso(-100), decidedByDisplayName: "Robin Admin", providerWriteAttempted: false,
    createdByDisplayName: "Ava Richter", createdByEmail: "ava.richter@contoso.example", createdAt: iso(-110), updatedAt: iso(-100),
    renewal: { date: "2026-07-31", seats: 5, state: "unconfirmed", reviewReason: null } },
  { id: "renewal-7", customerId: "cust-1", partnerCenterSubscriptionId: "pc-sub-teams-exploratory", actionType: "change_quantity", status: "executed",
    productTitle: "Teams Exploratory", requestedQuantity: 25, requestedSeatDelta: -15, decidedAt: iso(-300), executedAt: iso(-300), decidedByDisplayName: "Robin Admin",
    decisionNote: "Scheduled in Partner Center.", providerWriteAttempted: false, createdByDisplayName: "Ava Richter", createdByEmail: "ava.richter@contoso.example",
    verification: { state: "differs", readAt: iso(-271), expectedTotal: 25, observed: "Renews with 40 seats", reason: "Check the change in Partner Center." },
    createdAt: iso(-320), updatedAt: iso(-300), renewal: { date: "2026-03-14", seats: 40, state: "completed", reviewReason: null } },
  { id: "renewal-9", customerId: "cust-1", partnerCenterSubscriptionId: "inventory-1", actionType: "cancel", status: "renewal_pending",
    productTitle: "Business Premium 2", providerWriteAttempted: false, createdByDisplayName: "Ava Richter", createdByEmail: "ava.richter@contoso.example",
    createdAt: iso(-6), updatedAt: iso(-6), renewal: { date: "2026-04-20", seats: 2, state: "due", reviewReason: null } },
  { id: "renewal-10", customerId: "cust-1", partnerCenterSubscriptionId: "inventory-2", actionType: "change_quantity", status: "renewal_pending",
    productTitle: "Business Premium 3", requestedQuantity: 2, requestedSeatDelta: -1, providerWriteAttempted: false, createdByDisplayName: "Ava Richter", createdByEmail: "ava.richter@contoso.example",
    createdAt: iso(-8), updatedAt: iso(-8), renewal: { date: "2026-06-12", seats: 3, state: "unconfirmed", reviewReason: null } },
  { id: "renewal-11", customerId: "cust-1", partnerCenterSubscriptionId: "inventory-3", actionType: "cancel", status: "renewal_approved",
    productTitle: "Business Premium 4", decidedAt: iso(-120), decidedByDisplayName: "Robin Admin", providerWriteAttempted: false,
    createdByDisplayName: "Ava Richter", createdByEmail: "ava.richter@contoso.example", createdAt: iso(-130), updatedAt: iso(-120),
    renewal: { date: "2026-04-18", seats: 4, state: "unconfirmed", reviewReason: null } },
  { id: "renewal-12", customerId: "cust-1", partnerCenterSubscriptionId: "inventory-4", actionType: "cancel", status: "renewal_approved",
    productTitle: "Business Premium 5", decidedAt: iso(-125), decidedByDisplayName: "Robin Admin", providerWriteAttempted: false,
    createdByDisplayName: "Ava Richter", createdByEmail: "ava.richter@contoso.example", createdAt: iso(-135), updatedAt: iso(-125),
    renewal: { date: "2026-04-24", seats: 5, state: "unconfirmed", reviewReason: null } },
  { id: "renewal-8", customerId: "cust-1", partnerCenterSubscriptionId: "inventory-0", actionType: "cancel", status: "cancelled",
    productTitle: "Business Premium 1", providerWriteAttempted: false, createdByDisplayName: "Ava Richter", createdByEmail: "ava.richter@contoso.example",
    createdAt: iso(-400), updatedAt: iso(-390), renewal: { date: "2026-03-01", seats: 1, state: "closed", reviewReason: null } },
]

export function buildPreviewDrafts(): LicenseBasketDraft[] {
  const teams = previewCatalog.items.find(item => item.title === "Teams Premium")!
  return [
    {
      ...buildDraftFromCatalog(teams, selectedTerm(teams), "30"),
      confirmationNote: "Pilot for webinars and meeting recap features.",
    },
    {
      id: "draft-e3-reduction",
      source: "subscription",
      lineKind: "existing_subscription_change",
      title: "Microsoft 365 E3",
      subtitle: "210 seats • annual",
      actionType: "change_quantity",
      partnerCenterSubscriptionId: "pc-sub-e3",
      requestedQuantity: "200",
      requestedSeatDelta: "-10",
      targetOfferId: "CFQ7TTC0LFLZ",
      targetSkuId: "MICROSOFT_365_E3",
      targetAzureSubscriptionName: "",
      confirmationNote: "Reduce unused seats at the next opportunity.",
      sourceStatus: "active",
    },
    {
      id: "draft-azure-sandbox",
      source: "catalog",
      lineKind: "new_azure_request",
      title: "Create Azure subscription",
      subtitle: "Azure request under existing Azure Plan",
      actionType: "azure_subscription_create",
      partnerCenterSubscriptionId: "",
      requestedQuantity: "",
      requestedSeatDelta: "",
      targetOfferId: "AZURE_SUBSCRIPTION_REQUEST",
      targetSkuId: "AZURE_SUBSCRIPTION_REQUEST",
      targetAzureSubscriptionName: "Analytics Sandbox",
      confirmationNote: "Dedicated sandbox for analytics proof work.",
      sourceStatus: "catalog",
    },
  ]
}

export const previewCustomers: CustomerListItem[] = [
  {
    id: "cust-1",
    name: "Contoso Manufacturing",
    tenantId: "00000000-0000-0000-0000-000000000001",
    emailDomain: "contoso.example",
    status: "active",
    userCount: 4,
    allowedModules: ["autopilot", "licenses", "costs", "azure-costs"],
    autopilotPartnerCenterSyncEnabled: true,
    autopilotPartnerCenterLastSyncedAt: iso(-2),
    autopilotPartnerCenterDeviceCount: 16,
    autopilotPartnerCenterSyncEligibleDeviceCount: 16,
    licensesSyncEnabled: true,
    licensesLastSyncAttemptAt: iso(-1),
    licensesLastSyncSuccessAt: iso(-2),
    licensesLastSyncStatus: "success",
    licensesLastSyncError: undefined,
    licensesCommerceMode: "approval_required",
  },
]

const productFamilies = {
  "Microsoft 365 & Office": [
    "Microsoft 365 Business Premium", "Microsoft 365 E3", "Microsoft 365 Business Basic", "Microsoft 365 Business Standard",
    "Microsoft 365 E5", "Microsoft 365 Apps for business", "Office 365 E1", "Office 365 E3", "Exchange Online (Plan 1)",
    "Exchange Online (Plan 2)", "OneDrive for business", "SharePoint (Plan 1)", "Microsoft Viva Insights", "Visio Plan 2",
    "Planner and Project Plan 3", "Microsoft Clipchamp", "Microsoft Stream",
  ],
  "Security & identity": [
    "Microsoft Defender for Business", "Microsoft Defender for Office 365 (Plan 1)", "Microsoft Defender for Endpoint P2",
    "Microsoft Defender for Identity", "Microsoft Entra ID P1", "Microsoft Entra ID P2", "Microsoft Purview Suite",
    "Microsoft 365 E5 Information Protection and Governance", "Microsoft Cloud PKI",
  ],
  "Copilot & AI": ["Microsoft 365 Copilot", "Microsoft Copilot Studio", "Microsoft Dragon Copilot"],
  "Teams & voice": ["Microsoft Teams Essentials", "Teams Premium", "Microsoft Teams Rooms Pro", "Microsoft Teams Phone Standard",
    "Microsoft Teams Enterprise", "Microsoft Teams Domestic and International Calling Plan"],
  "Power Platform": ["Power Apps Premium", "Power Automate Premium", "Power Pages", "Power BI Pro", "Microsoft Fabric",
    "Power BI Premium Per User", "Dataverse Database Capacity add-on", "Power Automate Process"],
  "Dynamics 365": ["Dynamics 365 Business Central Essentials", "Dynamics 365 Sales Enterprise", "Dynamics 365 Finance",
    "Dynamics 365 Supply Chain Management Premium", "Dynamics 365 Field Service", "Dynamics 365 Commerce", "Dynamics 365 Customer Insights"],
  "Windows & devices": ["Windows 365 Business", "Windows 365 Enterprise", "Windows 365 Frontline", "Microsoft Intune Suite",
    "Microsoft Intune Plan 1", "Microsoft Intune Remote Help", "Windows 11 Enterprise E3", "Universal Print"],
  Other: ["Sustainability Manager", "Fictional cloud support"],
}

const previewTerms: CatalogTerm[] = [
  { termDuration: "P1M", billingPlan: "Monthly" },
  { termDuration: "P1Y", billingPlan: "Monthly" },
  { termDuration: "P1Y", billingPlan: "Annual" },
  { termDuration: "P3Y", billingPlan: "Annual" },
]

// Fictional IDs and prices, with both single-term and multi-term SKUs and a second page.
export const previewCatalog: LicenseCatalog = {
  market: "AT",
  listMonth: "2026-04-01",
  items: Object.entries(productFamilies).flatMap(([category, titles]) => titles.map(title => ({ title, category })))
    .map(({ title, category }, index) => {
      const trial = index % 12 === 11
      const subscription = previewSubscriptions.find(item => item.friendlyName === title)
      return {
        productId: subscription?.offerId || `PREVIEW-${100 + index}`, skuId: "1", title, productTitle: title, category, trial,
        description: `Preview license for ${title}. Each seat covers one person in your organisation.`,
        terms: trial ? [{ termDuration: "P1M", billingPlan: "None" }] : index % 5 === 4 ? [previewTerms[1]] : previewTerms,
      }
    }),
}

const previewUnits = new Map(previewCatalog.items.flatMap((offer, i) => offer.terms.map(term => [
  priceKey(offer, term), i % 9 === 8 ? null : (i + 2.5) * (term.billingPlan === "Annual" ? 12 : term.termDuration === "P1M" ? 1.2 : 1),
] as const)))

export const previewPrices: PreviewPrices = selections => ({
  currency: "EUR",
  items: selections.map(({ product, quantity }) => {
    const unit = previewUnits.get(product)
    const unitPrice = unit == null ? null : Math.round(unit * (quantity >= 10 ? 90 : 100)) / 100
    return { product, quantity, unitPrice }
  }),
})

// One list per customer and audience lives as long as the page, so a reload of the preview starts again.
const previewFavouriteLists = new Map<string, Map<string, FavouriteRef>>()

const previewTransports = new Map<string, FavouriteTransport>()

/**
 * Favourites without a server. The state picks an empty list, a list that cannot be read, saves that fail or saves that take a while.
 * The same scope and state always give the same object, so a re-render never looks like another customer.
 */
export function previewFavourites(scope: string, state: string | null) {
  const id = `${scope}|${state}`
  let transport = previewTransports.get(id)
  if (!transport) previewTransports.set(id, transport = createPreviewFavourites(scope, state))
  return transport
}

function createPreviewFavourites(scope: string, state: string | null): FavouriteTransport {
  const wait = (ms: number) => new Promise(resolve => setTimeout(resolve, ms))
  const list = () => {
    let saved = previewFavouriteLists.get(scope)
    if (!saved) {
      const starter: FavouriteRef[] = (state === "favourites-empty" ? [] : previewCatalog.items.filter(offer => ["Microsoft 365 E3", "Microsoft 365 Business Premium"].includes(offer.title)))
        .map(offer => ({ productId: offer.productId, skuId: offer.skuId }))
      // Saved long ago, since gone from the price list.
      if (state?.startsWith("favourites-unavailable")) starter.push({ productId: "CFQ7TTC0RETIRED", skuId: "0001" }, { productId: "CFQ7TTC0LEGACY", skuId: "0002" }, { productId: "CFQ7TTC0OLDER", skuId: "0003" })
      previewFavouriteLists.set(scope, saved = new Map(starter.map(ref => [favouriteKey(ref), ref])))
    }
    return saved
  }
  const current = new Set(previewCatalog.items.map(favouriteKey))
  return {
    async load(signal) {
      await wait(150)
      return signal.aborted || state === "favourites-error" ? null : [...list().values()].filter(ref => current.has(favouriteKey(ref)))
    },
    async loadUnavailable(signal) {
      await wait(150)
      return signal.aborted || state === "favourites-error" ? null : [...list().values()].filter(ref => !current.has(favouriteKey(ref)))
    },
    async save(ref, favourite) {
      await wait(state === "favourites-slow" ? 700 : 120)
      if (state === "favourites-save-error") return { ok: false }
      // One of the three old entries cannot be removed, so a run ends with a partial result.
      if (state === "favourites-unavailable-partial" && !favourite && ref.productId === "CFQ7TTC0LEGACY") return { ok: false }
      if (favourite) list().set(favouriteKey(ref), ref)
      else list().delete(favouriteKey(ref))
      return { ok: true }
    },
  }
}

export function previewPlan(item: LicenseSubscriptionSummaryItem, actions: LicenseCommerceActionSummary[], active: boolean) {
  const request = actions.find(action => action.partnerCenterSubscriptionId === item.partnerCenterSubscriptionId &&
    !["executed", "rejected", "cancelled", "failed"].includes(action.status))
  const seats = item.id === "sub-business-premium" ? 63 : item.id === "sub-e3" ? 204 : null
  const date = item.renewalRequest?.date
  const termEnd = date ? new Date(Date.parse(date + "T00:00:00Z") - 86_400_000).toISOString() : item.termEnd
  const stale = item.id === "sub-studio"
  return { ...item, termEnd, lastSeenAt: stale ? iso(-60) : item.lastSeenAt,
    renewalPlan: { seatsLastMonth: seats, openRequestId: active ? request?.id ?? null : null, stale,
      unavailableReason: active ? null : request ? "Open request · Customer suspended" : "Requests are unavailable for a suspended customer." } }
}

const previewTerm = (item: LicenseSubscriptionSummaryItem, state: string, quantity?: number) =>
  ({ state, quantity, termDay: termDayOf(item.termEnd) ?? undefined, attemptedAt: iso(0), expiresAt: iso(48) })

export function previewSeats(item: LicenseSubscriptionSummaryItem) {
  if (item.id === "sub-e3") return {
    readAt: iso(0), endOfTerm: previewTerm(item, "extended"), reported: true, total: 5, windows: [{ quantity: 2, until: iso(24) }, { quantity: 3, until: iso(72) }],
  }
  if (item.id === "sub-business-premium") return { readAt: iso(0), endOfTerm: previewTerm(item, "change", 64), reported: true, total: 0, windows: [] }
  if (item.id === "sub-notes") return { readAt: iso(0), endOfTerm: previewTerm(item, "renew"), reported: true, total: 0, windows: [] }
  return { reported: true, total: 0, windows: [] }
}
