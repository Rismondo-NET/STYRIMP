import ModuleAccessHint from "@/components/ModuleAccessHint"
import PortalShell from "@/components/PortalShell"
import CustomerLicensesPage from "@/components/CustomerLicensesPage"
import { safeAuth } from "@/lib/auth"
import { fetchInternalJson, InternalApiError, loadMe } from "@/lib/internal-api"
import { customerCanView, hasOnlyKnownRoles, outsideRole } from "@/lib/roles"
import type {
  CustomerLicenseCapabilities,
  LicenseSubscriptionSummaryItem,
} from "@/types/customers"
import { legacyOrdersHref } from "@/lib/navigation"
import { loadModuleAccess } from "@/lib/overview-loader"
import { notFound, redirect } from "next/navigation"
import { ADMIN_PREFIX } from "@/lib/navigation"

export const dynamic = "force-dynamic"

type PageProps = {
  searchParams?: Promise<{
    customerId?: string | string[]
    requestId?: string
    preview?: string
    mode?: string
    basket?: string
    tab?: string
  }>
}

async function loadOptionalJson<T>(path: string) {
  try {
    return { data: await fetchInternalJson<T>(path), error: null, status: 200 }
  } catch (error) {
    if (error instanceof InternalApiError) {
      return { data: null, error: error.message, status: error.status }
    }

    return { data: null, error: "Could not load license data right now.", status: 500 }
  }
}

export default async function CustomerLicensesRoute({ searchParams }: PageProps) {
  const resolvedSearchParams = await searchParams
  if (resolvedSearchParams?.preview === "1") {
    if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
    const query = new URLSearchParams()
    for (const key of ["mode", "basket", "tab", "requestId", "customerId"] as const) {
      const value = resolvedSearchParams[key]
      if (value !== undefined) for (const item of Array.isArray(value) ? value : [value]) query.append(key, item)
    }
    redirect(`/preview/customer-licenses?${query.toString()}`)
  }

  const orders = legacyOrdersHref("customer", resolvedSearchParams)
  if (orders) redirect(orders)

  const session = await safeAuth()

  if (!session) {
    redirect("/login")
  }

  const sessionRoles = session.user?.roles || []
  if (!hasOnlyKnownRoles(sessionRoles)) {
    redirect("/role-required")
  }

  const me = await loadMe()

  if (!me.customerId) {
    if (sessionRoles.some((role) => role.startsWith("Partner."))) {
      redirect(`${ADMIN_PREFIX}/licenses`)
    }

    redirect("/dashboard")
  }

  const [access, capabilitiesResult, subscriptionsResult] = await Promise.all([
    loadModuleAccess(),
    loadOptionalJson<CustomerLicenseCapabilities>(`/api/v1/customers/${me.customerId}/licenses/capabilities`),
    loadOptionalJson<LicenseSubscriptionSummaryItem[]>(`/api/v1/customers/${me.customerId}/licenses/subscriptions`),
  ])

  const inRole = customerCanView(me.roles, "licenses")
  const moduleDisabled = !access.licensesEnabled || capabilitiesResult.status === 403

  return (
    <PortalShell
      variant="customer"
      active="licenses"
      me={me}
      licensesEnabled={access.licensesEnabled}
      azureEnabled={access.azureEnabled} billingEnabled={access.billingEnabled}
      autopilotEnabled={access.autopilotEnabled}
      title={inRole ? undefined : "Licenses"}
    >
      {!inRole ? <div className="empty-panel"><p className="empty-panel-title">Licenses are not available</p><p className="empty-panel-copy">{outsideRole}</p></div> : <CustomerLicensesPage
        me={me}
        moduleDisabled={moduleDisabled}
        showPrices={access.pricesEnabled}
        azureEnabled={access.azureEnabled}
        moduleDisabledMessage={<>Licenses are not enabled for this organisation. <ModuleAccessHint roles={me.roles} /></>}
        initialCapabilities={capabilitiesResult.data}
        initialSubscriptions={subscriptionsResult.data ?? []}
        initialError={moduleDisabled ? null : subscriptionsResult.error ?? capabilitiesResult.error}
      />}
    </PortalShell>
  )
}
