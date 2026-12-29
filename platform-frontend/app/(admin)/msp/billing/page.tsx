import AzureReport from "@/components/billing/AzureReport"
import CustomerUnavailable from "@/components/CustomerUnavailable"
import AzureUsage, { BillingTabs, type SyncStatus } from "@/components/billing/AzureUsage"
import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import AdminBilling from "@/components/billing/AdminBilling"
import { requirePageSession } from "@/lib/page-session"
import { billing, type AdminLine, type Customer, type Estimate, type Lists } from "@/lib/billing"
import { hasPartnerAdminRole } from "@/lib/client-secrets/access.mjs"
import { loadPartnerScope } from "@/lib/partner-scope"
import { loadOptionalJson } from "@/lib/overview-loader"
import { ADMIN_PREFIX } from "@/lib/navigation"

export const dynamic = "force-dynamic"
export const metadata = { title: "Billing" }

export default async function BillingPage({ searchParams }: { searchParams: Promise<{ customerId?: string; tab?: string; month?: string; subscriptionId?: string }> }) {
  const session = await requirePageSession("admin")
  if (!hasPartnerAdminRole(session.user?.roles)) redirect("/dashboard")
  const query = await searchParams
  // Links from before the move to Settings.
  const moved = query.tab === "customers" ? "pricing" : query.tab === "lists" ? "price-lists" : null
  if (moved) redirect(`${ADMIN_PREFIX}/settings/${moved}${query.customerId ? `?customerId=${encodeURIComponent(query.customerId)}` : ""}`)
  if (query.tab === "azure") {
    const { me, customers, customer, problem, unavailableId } = await loadPartnerScope(query.customerId)
    return <PortalShell variant="admin" active="billing" me={me} customers={customers} customerId={customer?.id} unavailableId={unavailableId}>
      {customer ? <AzureReport admin customerId={customer.id} query={query} /> :
        <section className="billing-page"><h1 className="page-heading">Billing</h1><BillingTabs tab="azure" />
          <CustomerUnavailable problem={problem} canAdd /></section>}
    </PortalShell>
  }
  if (query.tab === "usage") {
    const [scope, sync] = await Promise.all([loadPartnerScope(query.customerId), loadOptionalJson<SyncStatus>(billing + "/azure-costs/sync")])
    return <PortalShell variant="admin" active="billing" me={scope.me} customers={scope.customers} customerId={scope.customer?.id} unavailableId={scope.unavailableId}>
      <AzureUsage initial={sync.data} />
    </PortalShell>
  }
  const [{ me, customers: all, customer: selected, unavailableId }, customers, lists] = await Promise.all([
    loadPartnerScope(query.customerId),
    loadOptionalJson<Customer[]>(billing + "/customers"),
    loadOptionalJson<Lists>(billing + "/lists"),
  ])
  const customer = customers.data?.find((item) => item.id === selected?.id)
  const estimate = customer ? (await loadOptionalJson<Estimate<AdminLine>>(`${billing}/customers/${customer.id}/estimate`)).data : null
  return <PortalShell variant="admin" active="billing" me={me} customers={all} customerId={customer?.id} unavailableId={unavailableId}>
    {customers.data ? <AdminBilling customers={customers.data} lists={lists.data} customer={customer} unavailableId={unavailableId} estimate={estimate} />
      : <div className="empty-panel" role="alert">Billing could not be loaded. Reload this page to try again.</div>}
  </PortalShell>
}
