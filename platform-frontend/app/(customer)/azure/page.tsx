import { redirect } from "next/navigation"
import { azureBillingUrl, type CostQuery } from "@/lib/azure-costs"
import AzurePage from "@/components/azure/AzurePage"
import PortalShell from "@/components/PortalShell"
import { portalAccess } from "@/lib/internal-api"
import { loadModuleAccess } from "@/lib/overview-loader"
import { ADMIN_PREFIX } from "@/lib/navigation"

export const dynamic = "force-dynamic"
export const metadata = { title: "Azure subscriptions" }

export default async function CustomerAzureRoute({ searchParams }: { searchParams: Promise<CostQuery> }) {
  const { me } = await portalAccess()
  if (!me.customerId) redirect(me.roles.some((role) => role.startsWith("Partner.")) ? `${ADMIN_PREFIX}/azure` : "/role-required")

  const query = await searchParams
  if (query.tab === "costs") redirect(azureBillingUrl(false, query))
  const access = await loadModuleAccess()
  return <PortalShell variant="customer" active="azure" me={me} licensesEnabled={access.licensesEnabled}
    autopilotEnabled={access.autopilotEnabled} azureEnabled={access.azureEnabled} billingEnabled={access.billingEnabled} pricesEnabled={access.pricesEnabled} changesEnabled={access.changesEnabled}>
    <AzurePage userId={me.userId} azureBilling={access.azureBilling} customerId={me.customerId} roles={me.roles} commerceMode={me.customer?.licensesCommerceMode} access={access.moduleError ? "unavailable" : access.azureEnabled ? "enabled" : "disabled"} />
  </PortalShell>
}
