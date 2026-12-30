import ModuleAccessHint from "@/components/ModuleAccessHint"
import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import OrdersPage from "@/components/licenses/OrdersPage"
import { portalAccess } from "@/lib/internal-api"
import { buildLinks, canOrderLicenses } from "@/lib/navigation"
import { loadModuleAccess, loadOptionalJson } from "@/lib/overview-loader"
import { customerCanView, outsideRole } from "@/lib/roles"
import type { CustomerLicenseCapabilities } from "@/types/customers"
import { ADMIN_PREFIX } from "@/lib/navigation"

export const dynamic = "force-dynamic"
export const metadata = { title: "Orders" }

export default async function CustomerOrdersRoute({ searchParams }: {
  searchParams: Promise<{ requestId?: string }>
}) {
  const { me, roles } = await portalAccess()
  if (!me.customerId) redirect(roles.includes("Partner.Admin") ? `${ADMIN_PREFIX}/orders` : "/dashboard")

  const access = await loadModuleAccess()
  const shell = { me, licensesEnabled: access.licensesEnabled, azureEnabled: access.azureEnabled,
    billingEnabled: access.billingEnabled, pricesEnabled: access.pricesEnabled, changesEnabled: access.changesEnabled, autopilotEnabled: access.autopilotEnabled }
  const { requestId } = await searchParams
  if (customerCanView(me.roles, "licenses") && !access.licensesEnabled && access.azureEnabled) {
    return <PortalShell variant="customer" active="orders" {...shell}>
      <OrdersPage userId={me.userId} key={`${me.customerId}:${requestId}`} audience="customer" customerId={me.customerId} requestId={requestId} azure />
    </PortalShell>
  }
  if (!customerCanView(me.roles, "licenses") || !access.licensesEnabled) {
    return <PortalShell variant="customer" active="orders" {...shell} title="Orders">
      <div className="empty-panel">
        <p className="empty-panel-title">Orders are not available</p>
        <p className="empty-panel-copy">{!customerCanView(me.roles, "licenses") ? outsideRole
          : access.moduleError ? "Access could not be checked. Reload the page to try again."
          : <>Licenses and Azure are not enabled. <ModuleAccessHint roles={me.roles} /></>}</p>
      </div>
    </PortalShell>
  }

  const base = `/api/v1/customers/${encodeURIComponent(me.customerId)}/licenses`
  const capabilities = await loadOptionalJson<CustomerLicenseCapabilities>(`${base}/capabilities`)
  const canOrder = capabilities.data?.canManageActions && canOrderLicenses({
    roles: me.roles, licensesEnabled: access.licensesEnabled, commerceMode: capabilities.data.commerceMode,
  })
  return <PortalShell variant="customer" active="orders" {...shell}>
    <OrdersPage userId={me.userId} key={`${me.customerId}:${requestId}`} audience="customer" customerId={me.customerId}
      requestId={requestId}
      newOrderHref={canOrder ? buildLinks({ variant: "customer", roles: me.roles }).licenses : undefined} />
  </PortalShell>
}
