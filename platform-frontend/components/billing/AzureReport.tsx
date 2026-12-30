import { reportWatch, type SyncStatus } from "@/lib/azure-sync"
import { billing } from "@/lib/billing"
import type { PortalBilling } from "./AzureUsage"
import AzureCosts from "@/components/azure/AzureCosts"
import type { CostQuery, Usage } from "@/lib/azure-costs"
import { loadOptionalJson } from "@/lib/overview-loader"

export default async function AzureReport({ admin, customerId, query, access }: {
  admin: boolean; customerId: string; query: CostQuery; access?: PortalBilling
}) {
  const path = `/api/v1/${admin ? "admin/" : ""}customers/${encodeURIComponent(customerId)}/azure/costs`
  const params = new URLSearchParams()
  if (query.month) params.set("month", query.month)
  if (query.subscriptionId) params.set("subscriptionId", query.subscriptionId)
  // Read status first. A publication between these reads can only make the report newer.
  const watch = admin ? reportWatch((await loadOptionalJson<SyncStatus>(billing + "/azure-costs/sync")).data) : null
  const { data, error } = await loadOptionalJson<Usage>(path + (params.size ? "?" + params : ""))
  return <AzureCosts watch={watch} admin={admin} customerId={customerId} data={data} error={error} access={access} />
}
