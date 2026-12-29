import { redirect } from "next/navigation"
import { azureBillingUrl, type CostQuery } from "@/lib/azure-costs"
import AzurePage from "@/components/azure/AzurePage"
import CustomerUnavailable from "@/components/CustomerUnavailable"
import PortalShell from "@/components/PortalShell"
import { requirePageSession } from "@/lib/page-session"
import { loadPartnerScope } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"
export const metadata = { title: "Azure subscriptions" }

type PageProps = { searchParams: Promise<CostQuery> }

export default async function AdminAzureRoute({ searchParams }: PageProps) {
  const session = await requirePageSession("admin")
  const roles = session.user?.roles ?? []
  if (!roles.includes("Partner.Admin")) redirect("/dashboard")

  const query = await searchParams
  if (query.tab === "costs") redirect(azureBillingUrl(true, query))
  const { me, customers, hasCustomers, customer, problem, unavailableId } = await loadPartnerScope(query.customerId)
  return <PortalShell variant="admin" active="azure" me={me} customerId={customer?.id} customers={customers} hasCustomers={hasCustomers} unavailableId={unavailableId}
    title={customer ? undefined : "Azure subscriptions"}>
    {customer ? <AzurePage userId={me.userId} customerId={customer.id} customers={customers} roles={roles} commerceMode={customer.licensesCommerceMode} />
      : <CustomerUnavailable problem={problem} canAdd={roles.includes("Partner.Admin")} />}
  </PortalShell>
}
