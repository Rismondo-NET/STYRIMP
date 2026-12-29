import { azureBillingUrl } from "@/lib/azure-costs"
import AzureSubscriptionsPage from "./AzureSubscriptionsPage"
import type { WorkspaceProps } from "./AzureWorkspace"

export default function AzurePage({ azureBilling, ...props }: WorkspaceProps & { azureBilling?: boolean }) {
  const admin = !!props.customers
  const link = (admin || azureBilling) && <a className="summary-link"
    href={azureBillingUrl(admin, { customerId: admin ? props.customerId : undefined })}>View costs</a>
  return <AzureSubscriptionsPage {...props} tabs={link} />
}
