import { Suspense } from "react"
import { fetchInternalJson, InternalApiError } from "@/lib/internal-api"
import { retryWindow } from "@/lib/retry-wait"
import AzureWorkspace, { type Inventory, type WorkspaceProps } from "./AzureWorkspace"

async function AzureData(props: WorkspaceProps) {
  const base = `/api/v1/${props.customers ? "admin/" : ""}customers/${encodeURIComponent(props.customerId)}/azure`
  let inventory: Inventory | undefined
  let status: number | undefined
  let wait: { seconds: number; until: number } | undefined
  try {
    inventory = await fetchInternalJson<Inventory>(`${base}/subscriptions`)
  } catch (error) {
    if (error instanceof InternalApiError) {
      status = error.status
      if (status === 429) wait = retryWindow(error.retryAfter)
    }
  }
  return <AzureWorkspace {...props} inventory={inventory} status={status} wait={wait} />
}

export default function AzureSubscriptionsPage(props: WorkspaceProps) {
  if (props.access === "disabled" || props.access === "unavailable") return <AzureWorkspace {...props} />
  return <Suspense key={props.customerId} fallback={<p role="status">Loading Azure subscriptions...</p>}>
    <AzureData {...props} />
  </Suspense>
}
