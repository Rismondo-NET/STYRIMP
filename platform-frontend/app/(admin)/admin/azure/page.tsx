import { redirect } from "next/navigation"
import AzurePage from "@/components/azure/AzurePage"
import CustomerUnavailable from "@/components/CustomerUnavailable"
import PortalShell from "@/components/PortalShell"
import { safeAuth } from "@/lib/auth"
import { loadPartnerScope } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"

type PageProps = { searchParams: Promise<{ customerId?: string | string[]; tab?: string; month?: string }> }

export default async function AdminAzureRoute({ searchParams }: PageProps) {
  const session = await safeAuth()
  if (!session) redirect("/login")
  const roles = session.user?.roles ?? []
  if (!roles.includes("Partner.Admin")) redirect("/dashboard")

  const query = await searchParams
  const { me, customers, customer, problem, unavailableId } = await loadPartnerScope(query.customerId)
  return <PortalShell variant="admin" active="azure" me={me} customerId={customer?.id} customers={customers} unavailableId={unavailableId}
    title={customer ? undefined : "Azure subscriptions"}>
    {customer ? <AzurePage tab={query.tab} month={query.month} customerId={customer.id} customers={customers} roles={roles} commerceMode={customer.licensesCommerceMode} />
      : <CustomerUnavailable problem={problem} canAdd={roles.includes("Partner.Admin")} />}
  </PortalShell>
}
