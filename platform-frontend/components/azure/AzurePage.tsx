import { canLoadCosts, type Usage } from "@/lib/azure-costs"
import { loadOptionalJson } from "@/lib/overview-loader"
import AzureCosts, { AzureTabs } from "./AzureCosts"
import AzureSubscriptionsPage from "./AzureSubscriptionsPage"
import type { WorkspaceProps } from "./AzureWorkspace"

export default async function AzurePage({ tab, month, billingEnabled, ...props }: WorkspaceProps & {
  tab?: string; month?: string; billingEnabled?: boolean
}) {
  const admin = !!props.customers
  const allowed = canLoadCosts(props.roles, props.access === "enabled", !!billingEnabled)
  if (allowed && tab === "costs") {
    const path = `/api/v1/${admin ? "admin/" : ""}customers/${encodeURIComponent(props.customerId)}/azure/costs`
    const { data } = await loadOptionalJson<Usage>(path + (month ? "?month=" + encodeURIComponent(month) : ""))
    return <AzureCosts admin={admin} data={data} />
  }
  return <AzureSubscriptionsPage {...props} tabs={allowed && <AzureTabs costs={false} />} />
}
