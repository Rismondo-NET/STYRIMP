import { redirect } from "next/navigation"
import { azureBillingUrl, type CostQuery } from "@/lib/azure-costs"
import AzurePage from "@/components/azure/AzurePage"
import PortalShell from "@/components/PortalShell"
import { safeAuth } from "@/lib/auth"
import { loadMe } from "@/lib/internal-api"
import { loadModuleAccess } from "@/lib/overview-loader"
import { hasOnlyKnownRoles } from "@/lib/roles"
import { ADMIN_PREFIX } from "@/lib/navigation"

export const dynamic = "force-dynamic"

export default async function CustomerAzureRoute({ searchParams }: { searchParams: Promise<CostQuery> }) {
  const session = await safeAuth()
  if (!session) redirect("/login")
  if (!hasOnlyKnownRoles(session.user?.roles)) redirect("/role-required")

  const me = await loadMe()
  if (!me.customerId) redirect(me.roles.some((role) => role.startsWith("Partner.")) ? `${ADMIN_PREFIX}/azure` : "/role-required")

  const query = await searchParams
  if (query.tab === "costs") redirect(azureBillingUrl(false, query))
  const access = await loadModuleAccess()
  return <PortalShell variant="customer" active="azure" me={me} licensesEnabled={access.licensesEnabled}
    autopilotEnabled={access.autopilotEnabled} azureEnabled={access.azureEnabled} billingEnabled={access.billingEnabled}>
    <AzurePage userId={me.userId} azureBilling={access.azureBilling} customerId={me.customerId} roles={me.roles} commerceMode={me.customer?.licensesCommerceMode} access={access.moduleError ? "unavailable" : access.azureEnabled ? "enabled" : "disabled"} />
  </PortalShell>
}
