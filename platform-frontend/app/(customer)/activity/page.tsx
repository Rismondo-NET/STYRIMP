import { redirect } from "next/navigation"
import ActivityPage from "@/components/ActivityPage"
import PortalShell from "@/components/PortalShell"
import { portalAccess } from "@/lib/internal-api"
import { loadModuleAccess } from "@/lib/overview-loader"
import { visibleAreas } from "@/lib/activity"
import { outsideRole } from "@/lib/roles"
import { ADMIN_PREFIX } from "@/lib/navigation"

export const dynamic = "force-dynamic"
export const metadata = { title: "Activity" }

export default async function CustomerActivityRoute() {
  const { me, roles } = await portalAccess()
  if (roles.some((role) => role.startsWith("Partner."))) redirect(`${ADMIN_PREFIX}/activity`)
  const access = await loadModuleAccess()
  if (!me.customerId) redirect("/dashboard")

  const open = visibleAreas({ variant: "customer", roles: me.roles, ...access }).length > 0
  return <PortalShell variant="customer" active="activity" me={me} title={open ? undefined : "Activity"}
    licensesEnabled={access.licensesEnabled} azureEnabled={access.azureEnabled} billingEnabled={access.billingEnabled} pricesEnabled={access.pricesEnabled} changesEnabled={access.changesEnabled} autopilotEnabled={access.autopilotEnabled}>
    {open ? <ActivityPage pricesEnabled={access.pricesEnabled} variant="customer" roles={me.roles} customerId={me.customerId}
      licensesEnabled={access.licensesEnabled} azureEnabled={access.azureEnabled} autopilotEnabled={access.autopilotEnabled} />
      : <div className="empty-panel">
        <p className="empty-panel-title">Activity is not available</p>
        <p className="empty-panel-copy">{access.moduleError ? "Access could not be checked. Reload the page to try again." : outsideRole}</p>
      </div>}
  </PortalShell>
}
