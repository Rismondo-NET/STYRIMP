import ModuleAccessHint from "@/components/ModuleAccessHint"
import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import OrdersPage from "@/components/licenses/OrdersPage"
import { safeAuth } from "@/lib/auth"
import { loadMe } from "@/lib/internal-api"
import { buildLinks, canOrderLicenses } from "@/lib/navigation"
import { loadModuleAccess, loadOptionalJson } from "@/lib/overview-loader"
import { customerCanView, hasOnlyKnownRoles, outsideRole } from "@/lib/roles"
import type { CustomerLicenseCapabilities, LicenseCommerceActionSummary, LicenseSubscriptionSummaryItem } from "@/types/customers"
import { ADMIN_PREFIX } from "@/lib/navigation"

export const dynamic = "force-dynamic"

export default async function CustomerOrdersRoute({ searchParams }: {
  searchParams: Promise<{ requestId?: string }>
}) {
  const session = await safeAuth()
  if (!session) redirect("/login")
  const roles = session.user?.roles ?? []
  if (!hasOnlyKnownRoles(roles)) redirect("/role-required")

  const me = await loadMe()
  if (!me.customerId) redirect(roles.includes("Partner.Admin") ? `${ADMIN_PREFIX}/orders` : "/dashboard")

  const access = await loadModuleAccess()
  const shell = { me, licensesEnabled: access.licensesEnabled, azureEnabled: access.azureEnabled,
    billingEnabled: access.billingEnabled, autopilotEnabled: access.autopilotEnabled }
  const { requestId } = await searchParams
  if (customerCanView(me.roles, "licenses") && !access.licensesEnabled && access.azureEnabled) {
    if (!requestId) redirect("/azure#requests")
    const requests = await loadOptionalJson<LicenseCommerceActionSummary[]>(
      `/api/v1/customers/${encodeURIComponent(me.customerId)}/azure/actions`)
    return <PortalShell variant="customer" active="azure" {...shell}>
      <OrdersPage userId={me.userId} key={`${me.customerId}:${requestId}`} audience="customer" initialActions={requests.data} requestId={requestId} azure />
    </PortalShell>
  }
  if (!customerCanView(me.roles, "licenses") || !access.licensesEnabled) {
    return <PortalShell variant="customer" active="orders" {...shell} title="Orders">
      <div className="empty-panel">
        <p className="empty-panel-title">Orders are not available</p>
        <p className="empty-panel-copy">{!customerCanView(me.roles, "licenses") ? outsideRole
          : access.moduleError ? "Access could not be checked. Reload the page to try again."
          : <>Licenses are not enabled. <ModuleAccessHint roles={me.roles} /></>}</p>
      </div>
    </PortalShell>
  }

  const base = `/api/v1/customers/${encodeURIComponent(me.customerId)}/licenses`
  const [requests, capabilities, subscriptions] = await Promise.all([
    loadOptionalJson<LicenseCommerceActionSummary[]>(`${base}/actions`),
    loadOptionalJson<CustomerLicenseCapabilities>(`${base}/capabilities`),
    loadOptionalJson<LicenseSubscriptionSummaryItem[]>(`${base}/subscriptions`),
  ])
  const canOrder = capabilities.data?.canManageActions && canOrderLicenses({
    roles: me.roles, licensesEnabled: access.licensesEnabled, commerceMode: capabilities.data.commerceMode,
  })
  return <PortalShell variant="customer" active="orders" {...shell}>
    <OrdersPage userId={me.userId} key={`${me.customerId}:${requestId}`} audience="customer" initialActions={requests.data}
      subscriptions={subscriptions.data ?? []} requestId={requestId}
      newOrderHref={canOrder ? buildLinks({ variant: "customer", roles: me.roles }).licenses : undefined} />
  </PortalShell>
}
