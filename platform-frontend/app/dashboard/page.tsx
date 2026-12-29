import { redirect } from "next/navigation"
import OverviewView from "@/components/OverviewView"
import { safeAuth } from "@/lib/auth"
import { loadMe } from "@/lib/internal-api"
import { loadModuleAccess, loadOverview } from "@/lib/overview-loader"
import { customerCanView, hasOnlyKnownRoles } from "@/lib/roles"
import { ADMIN_PREFIX } from "@/lib/navigation"

export const dynamic = "force-dynamic"

export default async function DashboardPage() {
  const session = await safeAuth()
  if (!session) redirect("/login")
  if (!hasOnlyKnownRoles(session.user?.roles)) redirect("/role-required")

  const me = await loadMe()
  if (!me.customerId) redirect(me.roles.some((role) => role.startsWith("Partner.")) ? `${ADMIN_PREFIX}/overview` : "/role-required")

  const access = await loadModuleAccess()
  const data = await loadOverview({ audience: "customer", customerId: me.customerId, ...access, autopilotEnabled: customerCanView(me.roles, "devices") ? access.autopilotEnabled : false })

  return <OverviewView variant="customer" me={me} {...access} licenseSync={me.customer} {...data} />
}
