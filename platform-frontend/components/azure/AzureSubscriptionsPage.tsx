import { Suspense } from "react"
import { fetchInternalJson, InternalApiError } from "@/lib/internal-api"
import type { LicenseCommerceActionSummary } from "@/types/customers"
import AzureWorkspace, { type Inventory, type WorkspaceProps } from "./AzureWorkspace"

async function AzureData(props: WorkspaceProps) {
  const base = `/api/v1/${props.customers ? "admin/" : ""}customers/${encodeURIComponent(props.customerId)}/azure`
  const [inventory, requests] = await Promise.allSettled([
    fetchInternalJson<Inventory>(`${base}/subscriptions`),
    fetchInternalJson<LicenseCommerceActionSummary[]>(`${base}/actions`),
  ])
  const status = inventory.status === "rejected" && inventory.reason instanceof InternalApiError ? inventory.reason.status : undefined
  return <AzureWorkspace {...props} inventory={inventory.status === "fulfilled" ? inventory.value : null}
    status={status} initialRequests={requests.status === "fulfilled" ? requests.value : null} />
}

export default function AzureSubscriptionsPage(props: WorkspaceProps) {
  if (props.access === "disabled" || props.access === "unavailable") return <AzureWorkspace {...props} />
  return <Suspense key={props.customerId} fallback={<p role="status">Loading Azure subscriptions...</p>}>
    <AzureData {...props} />
  </Suspense>
}
