import { redirect } from "next/navigation"
import PortalModules, { type ModuleOption } from "@/components/PortalModules"
import { portalAccess } from "@/lib/internal-api"
import { loadModuleAccess, loadOptionalJson } from "@/lib/overview-loader"
import { canManagePortalModules } from "@/lib/roles"

export const dynamic = "force-dynamic"
export const metadata = { title: "Portal modules" }

export default async function PortalModuleSettings() {
  const { me, roles } = await portalAccess()
  if (!canManagePortalModules(roles)) redirect("/dashboard")
  if (!me.customerId || !canManagePortalModules(me.roles)) redirect("/dashboard")
  const { data } = await loadOptionalJson<ModuleOption[]>(`/api/v1/customers/${encodeURIComponent(me.customerId)}/modules`)
  const fallback = data ? undefined : await loadModuleAccess()
  return <PortalModules me={me} initial={data} fallback={fallback} />
}
