import { redirect } from "next/navigation"
import AzureSubscriptionsPage from "@/components/azure/AzureSubscriptionsPage"
import PortalShell from "@/components/PortalShell"
import { safeAuth } from "@/lib/auth"
import { loadMe } from "@/lib/internal-api"
import { loadModuleAccess } from "@/lib/overview-loader"
import { hasOnlyKnownRoles } from "@/lib/roles"

export const dynamic = "force-dynamic"

export default async function CustomerAzureRoute() {
  const session = await safeAuth()
  if (!session) redirect("/login")
  if (!hasOnlyKnownRoles(session.user?.roles)) redirect("/role-required")

  const me = await loadMe()
  if (!me.customerId) redirect(me.roles.some((role) => role.startsWith("Partner.")) ? "/admin/azure" : "/role-required")

  const access = await loadModuleAccess()
  return <PortalShell variant="customer" active="azure" me={me} licensesEnabled={access.licensesEnabled}
    autopilotEnabled={access.autopilotEnabled} azureEnabled={access.azureEnabled} billingEnabled={access.billingEnabled}>
    <AzureSubscriptionsPage customerId={me.customerId} roles={me.roles} commerceMode={me.customer?.licensesCommerceMode} access={access.moduleError ? "unavailable" : access.azureEnabled ? "enabled" : "disabled"} />
  </PortalShell>
}
