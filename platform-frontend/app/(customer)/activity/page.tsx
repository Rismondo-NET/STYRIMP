import { redirect } from "next/navigation"
import ActivityPage from "@/components/ActivityPage"
import PortalShell from "@/components/PortalShell"
import { safeAuth } from "@/lib/auth"
import { loadMe } from "@/lib/internal-api"
import { loadModuleAccess } from "@/lib/overview-loader"
import { visibleAreas } from "@/lib/activity"
import { hasOnlyKnownRoles, outsideRole } from "@/lib/roles"
import { ADMIN_PREFIX } from "@/lib/navigation"

export const dynamic = "force-dynamic"

export default async function CustomerActivityRoute() {
  const session = await safeAuth()
  if (!session) redirect("/login")
  const roles = session.user?.roles ?? []
  if (!hasOnlyKnownRoles(roles)) redirect("/role-required")
  if (roles.some((role) => role.startsWith("Partner."))) redirect(`${ADMIN_PREFIX}/activity`)

  const [me, access] = await Promise.all([loadMe(), loadModuleAccess()])
  if (!me.customerId) redirect("/dashboard")

  const open = visibleAreas({ variant: "customer", roles: me.roles, ...access }).length > 0
  return <PortalShell variant="customer" active="activity" me={me} title={open ? undefined : "Activity"}
    licensesEnabled={access.licensesEnabled} azureEnabled={access.azureEnabled} billingEnabled={access.billingEnabled} autopilotEnabled={access.autopilotEnabled}>
    {open ? <ActivityPage variant="customer" roles={me.roles} customerId={me.customerId}
      licensesEnabled={access.licensesEnabled} azureEnabled={access.azureEnabled} autopilotEnabled={access.autopilotEnabled} />
      : <div className="empty-panel">
        <p className="empty-panel-title">Activity is not available</p>
        <p className="empty-panel-copy">{access.moduleError ? "Access could not be checked. Reload the page to try again." : outsideRole}</p>
      </div>}
  </PortalShell>
}
