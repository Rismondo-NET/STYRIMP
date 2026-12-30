import { redirect } from "next/navigation"
import ModuleAccessHint from "@/components/ModuleAccessHint"
import PortalShell from "@/components/PortalShell"
import ChangeRequestsPage from "@/components/change-requests/ChangeRequestsPage"
import { portalAccess } from "@/lib/internal-api"
import { ADMIN_PREFIX } from "@/lib/navigation"
import { loadModuleAccess } from "@/lib/overview-loader"

export const dynamic = "force-dynamic"
export const metadata = { title: "Change requests" }

export default async function CustomerChangeRequestsRoute({ searchParams }: {
  searchParams: Promise<{ status?: string; search?: string; kind?: string }>
}) {
  const { me, roles } = await portalAccess()
  if (!me.customerId) redirect(roles.includes("Partner.Admin") ? `${ADMIN_PREFIX}/change-requests` : "/dashboard")
  const access = await loadModuleAccess()
  const shell = { me, licensesEnabled: access.licensesEnabled, azureEnabled: access.azureEnabled,
    billingEnabled: access.billingEnabled, pricesEnabled: access.pricesEnabled, changesEnabled: access.changesEnabled, autopilotEnabled: access.autopilotEnabled }
  if (!access.changesEnabled) {
    return <PortalShell variant="customer" active="changes" {...shell} title="Change requests">
      <div className="empty-panel">
        <p className="empty-panel-title">Change requests are not available</p>
        <p className="empty-panel-copy">{access.moduleError ? "Access could not be checked. Reload the page to try again."
          : me.mayRequestChanges === false ? "Your partner has not given you the right to request changes. Ask them if you need it."
            : <>Change requests are not turned on for your organisation. <ModuleAccessHint roles={me.roles} /></>}</p>
      </div>
    </PortalShell>
  }
  const query = await searchParams
  return <PortalShell variant="customer" active="changes" {...shell}>
    <ChangeRequestsPage userId={me.userId} audience="customer" customerId={me.customerId} canCreate initial={query} />
  </PortalShell>
}
