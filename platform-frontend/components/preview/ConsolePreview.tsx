"use client"

import { useEffect, useMemo, useState, type ComponentProps } from "react"
import { useSearchParams } from "next/navigation"
import { subscriptionPreview } from "./subscription-pages"
import { seatPreview } from "./seat-comparison"
import { azureBillingUrl } from "@/lib/azure-costs"
import AzureWorkspace from "@/components/azure/AzureWorkspace"
import { azureInventory, commercePreview, previewRights } from "./commerce-request"
import PortalShell from "@/components/PortalShell"
import { buildOverview } from "@/lib/overview"
import OrdersPage from "@/components/licenses/OrdersPage"
import { buildLinks, canOrderLicenses } from "@/lib/navigation"
import { everyCustomer, selectCustomer } from "@/lib/customer-selection"
import OverviewView from "@/components/OverviewView"
import { softwareFixture } from "./software"
import AutopilotDevicesPage from "@/components/AutopilotDevicesPage"
import CustomerUnavailable from "@/components/CustomerUnavailable"
import LicenseWorkbench, { type LicenseBasketDraft } from "@/components/licenses/LicenseWorkbench"
import { Button } from "@/components/ui/button"
import { requestBody } from "@/lib/license-requests"
import type { LicenseCommerceActionSummary } from "@/types/customers"
import LoginView from "@/components/LoginView"
import RoleRequiredView from "@/components/RoleRequiredView"
import { MissingMarkup } from "@/components/licenses/MissingMarkup"
import { isPlanner } from "@/lib/renewal-planner"
import { buildPreviewDrafts, buildPreviewMe, previewActions, renewalActions, previewCatalog, previewFavourites, previewPrices, previewSeats, previewPlan, inventorySubscriptions, previewReturnWindows, previewSubscriptions, resolvePreviewMode, windowPagesPreview, windowSubscriptions } from "@/components/licenses/preview-fixtures"
import { autopilotCustomers, switcherPreviewCustomers, capabilities, devices, fixtureRequest, inventoryRequest, registrationRequest, groups } from "./fixtures"
import SettingsNav from "@/components/SettingsNav"
import ClientSecretsPage from "@/components/client-secrets/ClientSecretsPage"
import { buildClientSecretsFixture, createClientSecretsFixtureRequest } from "./client-secrets-request"

const interruptedWrite: typeof fetch = (input, init) => init?.method && init.method !== "GET"
  ? Promise.reject(new TypeError("Preview connection lost")) : fixtureRequest(input, init)

// The preview builds its rows again on every address change. Keep the first ones, so decisions survive a new filter.
function PreviewOrders(props: ComponentProps<typeof OrdersPage>) {
  const [{ send }] = useState(props)
  return <OrdersPage {...props} send={send} />
}

function PreviewAzure(props: ComponentProps<typeof AzureWorkspace>) {
  const [{ send }] = useState(props)
  return <AzureWorkspace {...props} send={send} />
}

export default function ConsolePreview({ page, mode: rawMode, mixedBasket }: { page: string; mode?: string; mixedBasket: boolean }) {
  const searchParams = useSearchParams()
  const state = searchParams.get("state")
  const previewComparison = useMemo(() => seatPreview(state), [state])
  const sendRegistration = useMemo(() => registrationRequest(state), [state])
  const [sendSubscriptions] = useState(subscriptionPreview)
  const [sendWindows] = useState(windowPagesPreview)
  const [clientSecrets] = useState(() => buildClientSecretsFixture(state))
  const [clientSecretsRequest] = useState(() => createClientSecretsFixtureRequest(clientSecrets, state))
  const isOrders = page.endsWith("-orders")
  const switcherCustomers = searchParams.get("customers") === "many" ? switcherPreviewCustomers
    : isOrders || page.endsWith("-licenses") ? switcherPreviewCustomers.slice(0, 3) : autopilotCustomers
  const audience = page.startsWith("customer-") || page === "dashboard" ? "customer" : "admin"
  const mode = resolvePreviewMode(rawMode)
  const syncEnabled = state !== "sync-off"
  const selectedIds = searchParams.getAll("customerId")
  const requested = isOrders && (selectedIds.length > 1 || selectedIds[0] === "") ? "invalid" : searchParams.get("customerId")
  const showAll = page === "admin-orders" && requested === everyCustomer
  const selection = selectCustomer(switcherCustomers, audience === "admin" ? requested : undefined)
  const selectedCustomer = selection.customer?.id ?? ""
  const [actions, setActions] = useState(() => {
    if (state === "empty") return []
    if (isOrders && ["inventory", "partial", "expired", "decision-denied", "decision-conflict"].includes(state ?? "")) return Array.from({ length: 1000 }, (_, index) => ({
      ...previewActions[1], id: `order-${index}`, productTitle: `Subscription ${index + 1}${index % 4 ? "" : " for the regional customer support and engineering teams"}`,
    }))
    if (isOrders && state === "decisions") return ["approved", "rejected", "cancelled", "executed", "failed"].map((status, index) => ({
      ...previewActions[0], id: `decision-${index}`, status, updatedAt: previewActions[0].decidedAt!,
      decisionNote: status === "rejected" ? "The subscription already has enough seats." : null,
      failureReason: status === "failed" ? "The requested offer is no longer available." : null,
    }))
    if (state === "renewals") return [...renewalActions, ...previewActions]
    return previewActions
  })
  // A refresh of the inventory: a page address starts with it, and the event of the browser check changes it while the page is open.
  const [seats, setSeats] = useState<Record<string, number>>(() => searchParams.get("inventory") === "fell" ? { "pc-sub-business-premium": 50 } : ({} as Record<string, number>))
  useEffect(() => {
    const change = (event: Event) => setSeats(current => ({ ...current, ...(event as CustomEvent<Record<string, number>>).detail }))
    window.addEventListener("preview-seats", change)
    return () => window.removeEventListener("preview-seats", change)
  }, [])
  const refreshed = useMemo(() => previewSubscriptions.map(item => seats[item.partnerCenterSubscriptionId] == null ? item
    : { ...item, quantity: seats[item.partnerCenterSubscriptionId] }), [seats])
  const [retriedCatalog, setRetriedCatalog] = useState(false)
  const [lastSyncAt, setLastSyncAt] = useState(state === "windows-stale" ? "2026-04-17T10:00:00Z" : "2026-04-20T17:23:00Z")
  const initialDrafts = useMemo(() => mixedBasket ? buildPreviewDrafts() : [], [mixedBasket])
  const organisationAccount = audience === "customer" && searchParams.get("account") === "organisation"
  const me = { ...buildPreviewMe(audience, mode), organisationAccount, accountMethod: audience === "admin"
    ? "Signed in as staff" : organisationAccount ? "Your organisation's account" : "Guest of your provider" }
  if (page === "admin-overview" && searchParams.get("role") === "operator") me.roles = ["Partner.DeviceOperator"]
  if (audience === "customer" && searchParams.get("role") === "viewer") me.roles = ["Customer.Viewer"]
  const customer = switcherCustomers.find((item) => item.id === selectedCustomer) || switcherCustomers[0]
  const admin = audience === "admin"
  const viewer = me.roles.includes("Customer.Viewer")
  const azureOnly = !admin && isOrders && searchParams.get("licenses") === "disabled"
  const licensesOnly = !admin && isOrders && searchParams.get("azure") === "disabled"
  const visibleRequests = actions.filter(row => {
    const azure = row.actionType.startsWith("azure_") || row.azureSubscription
    return azure ? !licensesOnly : !azureOnly
  }).map(row => previewRights({ ...row, customerId: selectedCustomer }, admin, viewer))
  const deviceCustomerId = selection.customer?.id ?? selectedCustomer
  async function submitPreviewBasket(drafts: LicenseBasketDraft[]) {
    const now = new Date().toISOString()
    // The marks show what would be sent, built by the code that sends it.
    performance.mark("basket " + JSON.stringify(drafts.map(requestBody)))
    const created: LicenseCommerceActionSummary[] = drafts.map((draft) => ({
      id: `preview-${draft.id}-${now}`, customerId: selectedCustomer,
      ...(draft.atRenewal && draft.renewalDate && { renewal: {
        date: draft.renewalDate, state: mode === "approval_required" ? "waiting" as const : "approved" as const, reviewReason: null,
        seats: previewSubscriptions.find(item => item.partnerCenterSubscriptionId === draft.partnerCenterSubscriptionId)?.quantity ?? 0 } }),
      partnerCenterSubscriptionId: draft.partnerCenterSubscriptionId || null,
      actionType: draft.actionType,
      status: mode === "approval_required" ? draft.atRenewal ? "renewal_pending" : "pending_approval" : draft.atRenewal ? "renewal_approved" : "approved",
      requestedQuantity: draft.actionType !== "cancel" && draft.requestedQuantity ? Number(draft.requestedQuantity) : null,
      requestedSeatDelta: draft.actionType !== "cancel" && draft.requestedSeatDelta ? Number(draft.requestedSeatDelta) : null,
      targetOfferId: draft.targetOfferId || null, targetSkuId: draft.targetSkuId || null,
      productTitle: draft.productTitle, termDuration: draft.termDuration, billingPlan: draft.billingPlan,
      targetAzureSubscriptionName: draft.targetAzureSubscriptionName || null,
      confirmationNote: draft.confirmationNote || null, failureReason: null, providerWriteAttempted: false,
      createdByDisplayName: me.displayName, createdByEmail: me.email, createdAt: now, updatedAt: now, executedAt: null,
    }))
    setActions((current) => [...created, ...current])
    return { submittedDraftIds: drafts.map((draft) => draft.id) }
  }
  if (page === "login") return <LoginView preview />
  if (page === "role-required") return <RoleRequiredView preview />
  if (admin && !selection.customer && !showAll && page !== "client-secrets") {
    return <PortalShell preview variant="admin" active={isOrders ? "orders" : "overview"} title={isOrders ? "Orders" : undefined} me={me} customers={switcherCustomers} unavailableId={requested ?? undefined}>
      <CustomerUnavailable problem={selection.problem} canAdd />
    </PortalShell>
  }
  if (page === "dashboard" || page === "admin-overview") {
    const failed = { data: null, error: "Unavailable in this preview state" }
    const uploads = devices.map((device, index) => ({ ...device, uploadedDate: new Date(Date.UTC(2026, 3, index < 12 ? 18 : 20, 12, index < 12 ? 0 : index)).toISOString() }))
    return <OverviewView preview pricesEnabled={!admin && state !== "no-prices"} softwareFixture={softwareFixture(state)} readAt={state === "stale" ? "2026-04-24T11:00:00Z" : "2026-04-20T18:00:00Z"} variant={audience} me={me} customerId={selectedCustomer} customers={switcherCustomers}
      canRegisterDevices={capabilities.canUploadToExistingDeviceGroup} licensesEnabled={searchParams.get("licenses") !== "disabled"} azureEnabled customerStatus={customer.status}
      autopilotEnabled={searchParams.get("autopilot") !== "disabled"}
      licenseSync={state === "unsynced" ? { licensesSyncEnabled: true } : { licensesSyncEnabled: state !== "partial", licensesLastSyncSuccessAt: state === "windows-stale" ? "2026-04-17T10:00:00Z" : "2026-04-20T17:23:00Z", licensesLastSyncStatus: "success" }}
      returnWindows={admin ? previewReturnWindows(state) : null}
      devices={state === "error" ? failed : { data: { items: state === "empty" ? [] : uploads, totalCount: state === "empty" ? 0 : uploads.length, deviceGroupCount: groups.length, hasMore: false, nextCursor: null, message: null, unavailableDeviceGroups: state === "partial" ? [{ deviceGroupId: groups[0].deviceGroupId, deviceGroupName: groups[0].deviceGroupName, snapshotDeviceCount: 0, snapshotSyncedAt: null }] : [] }, error: null }}
      subscriptions={state === "error" ? failed : { data: state === "empty" || state === "unsynced" ? [] : state === "calm" ? previewSubscriptions.filter((item) => item.status === "active").map(item => ({ ...item, termEnd: null })) : previewSubscriptions, error: null }}
      requests={{ data: state === "empty" || state === "calm" ? [] : state === "renewals" ? [...renewalActions, ...previewActions] : previewActions, error: null }} />
  }
  const allCustomers = page === "client-secrets"
  const scopedCustomers = showAll ? switcherCustomers.filter(item => item.status === "active") : allCustomers ? autopilotCustomers : [customer]
  const attention = { items: scopedCustomers.flatMap(item => {
    const links = buildLinks({ variant: audience, roles: me.roles, customerId: item.id, preview: true })
    const missing = { data: null, error: "Preview unavailable" }
    return buildOverview({
      readAt: "2026-04-20T18:00:00Z", audience: audience === "admin" ? "partner" : "customer", partnerAdmin: admin, customerStatus: item.status,
      canRequest: false, canOrder: false, canRegisterDevices: false, links,
      licensesEnabled: item.allowedModules.includes("licenses"), licenseSync: { ...item, licensesSyncEnabled: syncEnabled },
      subscriptions: state === "error" ? missing : { data: state === "empty" ? [] : previewSubscriptions, error: null },
      requests: state === "error" ? missing : { data: state === "empty" ? [] : actions, error: null },
      devices: { data: { items: devices, totalCount: devices.length, deviceGroupCount: groups.length, hasMore: false, nextCursor: null, message: null }, error: null },
    }).attention.map(alert => ({ ...alert, id: `${item.id}:${alert.id}`, customer: item.name }))
  }) }
  const scope = requested && selection.customer ? { customerId: selection.customer.id } : { unavailableId: requested ?? undefined }
  if (page === "client-secrets") return <PortalShell customers={switcherCustomers} {...scope} preview attention={attention} previewClientSecrets={clientSecrets} variant="admin" active="settings" title="App registrations" subtitle="These are suggested Entra names. Existing apps keep their names, IDs and assignments." me={me}>
    <SettingsNav active="clientSecrets" preview />
    <ClientSecretsPage preview missingHosts={["external", "customer"]} staffRedirects={["https://console.example.test/api/auth/callback/azure-ad"]} portalRedirects={["https://console.example.test/api/customer-auth/callback/customer"]} signedInAt={clientSecrets.access?.inventory ?? undefined} initialStatus={clientSecrets} request={clientSecretsRequest} />
  </PortalShell>
  if (page.endsWith("-azure")) {
    const plans = azureInventory.plans ?? []
    const inventory = state === "error" ? null : state === "empty" ? { ...azureInventory, plans: [] }
      : state === "inventory" ? { ...azureInventory, plans: plans.map((plan, index) => index === 0 ? plan : {
        ...plan, subscriptions: plan.subscriptions.map(subscription => ({ ...subscription, id: plans[0].subscriptions[0].id })),
      }) } : azureInventory
    return <PortalShell preview attention={attention} pricesEnabled={!admin && state !== "no-prices"} variant={audience} active="azure"
      licensesEnabled azureEnabled billingEnabled={!viewer} me={me} customerId={selectedCustomer} customers={switcherCustomers}>
      <PreviewAzure userId={me.userId} tabs={!viewer && <a className="summary-link" href={azureBillingUrl(admin, { customerId: admin ? selectedCustomer : undefined }, true)}>View costs</a>} key={selectedCustomer} customerId={selectedCustomer} roles={me.roles} commerceMode={mode}
        customers={admin ? switcherCustomers : undefined}
        send={commercePreview(visibleRequests.filter(row => row.actionType.startsWith("azure_") || row.azureSubscription),
          selectedCustomer, admin, mode)}
        inventory={inventory} />
    </PortalShell>
  }
  const canOrder = customer.status === "active" && canOrderLicenses({ roles: me.roles, licensesEnabled: true, commerceMode: mode })
  if (isOrders) {
    const requestId = searchParams.get("requestId") ?? undefined
    const rows = scopedCustomers.flatMap(item => visibleRequests.map(row => ({
      ...row, customerId: item.id, customerName: showAll ? item.name : undefined,
      id: showAll && item !== switcherCustomers[0] ? `${item.id}-${row.id}` : row.id,
    }))).filter(row => state !== "calm" || row.status === "executed")
    const links = buildLinks({ variant: audience, roles: me.roles, customerId: selectedCustomer, preview: true })
    return <PortalShell preview attention={attention} pricesEnabled={!admin && state !== "no-prices"} variant={audience} active="orders" allCustomers={admin}
      licensesEnabled={!azureOnly} azureEnabled={!licensesOnly} me={me} customerId={showAll ? undefined : selectedCustomer} customers={switcherCustomers}>
      <PreviewOrders userId={me.userId} key={`${showAll}:${selectedCustomer}:${requestId}:${azureOnly}:${licensesOnly}`} audience={audience} allCustomers={showAll} requestId={requestId}
        customerId={showAll ? undefined : selectedCustomer}
        azure={azureOnly}
        newOrderHref={!showAll && !azureOnly && canOrder ? links.licenses : undefined} send={commercePreview(rows, selectedCustomer, admin, mode, !showAll && customer.status !== "active" ? "error" : state)} />
    </PortalShell>
  }
  const isLicenses = page.endsWith("licenses")
  const subscriptions = isPlanner(admin, searchParams.get("renewal") ?? "")
    ? refreshed.map(item => {
      const row = previewPlan(item, actions, customer.status === "active")
      if (state === "changed-offer") return { ...row, offerId: "REPLACEMENT:001:AT" }
      if (state === "changed-sku") return { ...row, skuPartNumber: "REPLACEMENT" }
      return row
    }) : refreshed
  return <PortalShell preview attention={attention} pricesEnabled={!admin && state !== "no-prices"} variant={audience} active={isLicenses ? "licenses" : "devices"} licensesEnabled azureEnabled me={me} customerId={isLicenses ? selectedCustomer : page === "admin-devices" ? deviceCustomerId : undefined} customers={switcherCustomers}>
    {isLicenses ?
      <LicenseWorkbench key={selectedCustomer} audience={audience} tenantId={customer.tenantId} commerceMode={mode}
        previewComparison={previewComparison}
        previewSender={state === "paged" ? sendSubscriptions : state === "windows-paged" ? sendWindows : undefined}
        subscriptions={state === "empty" ? [] : state === "inventory" ? inventorySubscriptions : state?.startsWith("windows") ? windowSubscriptions : subscriptions} canManageActions={canOrder}
        preview previewTime={Date.parse("2026-04-20T18:00:00Z")} exportCustomerId={admin ? selectedCustomer : undefined} syncEnabled={admin ? syncEnabled : undefined}
        isLoading={state === "loading"}
        previewCatalog={state === "empty" ? { market: "AT", listMonth: null, items: [] } : state === "catalog-loading" ? undefined
          : state === "catalog-error" && !retriedCatalog ? null : previewCatalog}
        previewFavourites={previewFavourites(`${audience}:${selectedCustomer}`, state)} previewSeats={previewSeats} onRetryPreview={() => setRetriedCatalog(true)} previewPrices={state === "no-prices" ? undefined : state === "no-markup" ? () => ({ currency: "EUR", items: [] }) : previewPrices}
        shopNotice={state === "no-markup" && audience === "admin" ? <MissingMarkup href="/preview/pricing" customerHref="/preview/customer" /> : null}
        error={state === "error" ? "License data could not be loaded." : null}
        userId={me.userId} azureHref={`/preview/${audience}-azure?customerId=${selectedCustomer}`} lastSyncAt={lastSyncAt}
        headerActions={audience === "admin" ? <Button variant="outline" onClick={() => setLastSyncAt(new Date().toISOString())}>Sync now</Button> : null}
        initialDrafts={initialDrafts} onSubmitBasket={submitPreviewBasket} /> :
      <AutopilotDevicesPage key={deviceCustomerId} customerName={customer.name} mode={audience} me={me} customerId={deviceCustomerId} request={state === "unconfirmed" ? interruptedWrite : state === "inventory" ? inventoryRequest : sendRegistration} />}
  </PortalShell>
}
