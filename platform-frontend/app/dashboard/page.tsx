import { redirect } from "next/navigation"
import OverviewView from "@/components/OverviewView"
import { portalAccess } from "@/lib/internal-api"
import { loadModuleAccess, loadOverview } from "@/lib/overview-loader"
import { customerCanView } from "@/lib/roles"
import { ADMIN_PREFIX } from "@/lib/navigation"

export const dynamic = "force-dynamic"
export const metadata = { title: "Overview" }

export default async function DashboardPage() {
  const { me } = await portalAccess()
  if (!me.customerId) redirect(me.roles.some((role) => role.startsWith("Partner.")) ? `${ADMIN_PREFIX}/overview` : "/role-required")

  const access = await loadModuleAccess()
  const data = await loadOverview({ audience: "customer", customerId: me.customerId, ...access, autopilotEnabled: customerCanView(me.roles, "devices") ? access.autopilotEnabled : false })

  return <OverviewView variant="customer" me={me} {...access} disabledModules={me.customer?.disabledModules} licenseSync={me.customer} {...data} />
}
