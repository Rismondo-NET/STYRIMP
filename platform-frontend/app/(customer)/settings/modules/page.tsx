import { redirect } from "next/navigation"
import PortalModules, { type ModuleOption } from "@/components/PortalModules"
import { safeAuth } from "@/lib/auth"
import { loadMe } from "@/lib/internal-api"
import { loadOptionalJson } from "@/lib/overview-loader"
import { canManagePortalModules, hasOnlyKnownRoles } from "@/lib/roles"

export const dynamic = "force-dynamic"

export default async function PortalModuleSettings() {
  const session = await safeAuth()
  if (!session) redirect("/login")
  if (!hasOnlyKnownRoles(session.user?.roles)) redirect("/role-required")
  if (!canManagePortalModules(session.user?.roles)) redirect("/dashboard")
  const me = await loadMe()
  if (!me.customerId || !canManagePortalModules(me.roles)) redirect("/dashboard")
  const { data } = await loadOptionalJson<ModuleOption[]>(`/api/v1/customers/${encodeURIComponent(me.customerId)}/modules`)
  return <PortalModules me={me} initial={data} />
}
