import Quotations from "@/components/billing/Quotations"
import AccountingInvoices from "@/components/billing/AccountingInvoices"
import AzureReport from "@/components/billing/AzureReport"
import PartnerInvoicesPage from "@/components/billing/PartnerInvoicesPage"
import { loadInvoiceView, type InvoiceQuery } from "@/lib/partner-invoices-loader"
import CustomerUnavailable from "@/components/CustomerUnavailable"
import AzureUsage, { BillingTabs, type SyncStatus } from "@/components/billing/AzureUsage"
import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import RecurringSalesPage from "@/components/billing/RecurringSalesPage"
import type { RecurringSales } from "@/lib/recurring-sales"
import AdminBilling from "@/components/billing/AdminBilling"
import { requirePageSession } from "@/lib/page-session"
import { billing, type AdminLine, type Customer, type Estimate, type Lists } from "@/lib/billing"
import { hasPartnerAdminRole } from "@/lib/client-secrets/access.mjs"
import { loadPartnerScope } from "@/lib/partner-scope"
import { loadOptionalJson } from "@/lib/overview-loader"
import { ADMIN_PREFIX } from "@/lib/navigation"

export const dynamic = "force-dynamic"
export const metadata = { title: "Billing" }

export default async function BillingPage({ searchParams }: { searchParams: Promise<InvoiceQuery & { customerId?: string; subscriptionId?: string }> }) {
  const session = await requirePageSession("admin")
  if (!hasPartnerAdminRole(session.user?.roles)) redirect("/dashboard")
  const query = await searchParams
  // Links from before the move to Settings.
  const moved = query.tab === "customers" ? "pricing" : query.tab === "lists" ? "price-lists" : null
  if (moved) redirect(`${ADMIN_PREFIX}/settings/${moved}${query.customerId ? `?customerId=${encodeURIComponent(query.customerId)}` : ""}`)
  if (query.tab === "quotations" || query.tab === "azure" || query.tab === "customer-invoices") {
    const { me, customers, hasCustomers, customer, problem, unavailableId } = await loadPartnerScope(query.customerId)
    return <PortalShell variant="admin" active="billing" me={me} hasCustomers={hasCustomers} customers={customers} customerId={customer?.id} unavailableId={unavailableId}>
      {customer ? query.tab === "quotations" ? <Quotations key={customer.id} staff customerId={customer.id} name={customer.name} userId={me.userId} />
        : query.tab === "customer-invoices" ? <AccountingInvoices key={customer.id} admin customerId={customer.id} />
        : <AzureReport admin customerId={customer.id} query={query} /> :
        <section className="billing-page"><h1 className="page-heading">Billing</h1><BillingTabs tab={query.tab} />
          <CustomerUnavailable problem={problem} canAdd /></section>}
    </PortalShell>
  }
  if (query.tab === "recurring-sales") {
    const [scope, report] = await Promise.all([loadPartnerScope(query.customerId, false), loadOptionalJson<RecurringSales>(billing + "/recurring-sales")])
    return <PortalShell variant="admin" active="billing" me={scope.me} customers={scope.customers} hasCustomers={scope.hasCustomers} customerId={scope.customer?.id} unavailableId={scope.unavailableId}>
      <RecurringSalesPage report={report.data} />
    </PortalShell>
  }
  if (query.tab === "usage") {
    const [scope, sync] = await Promise.all([loadPartnerScope(query.customerId), loadOptionalJson<SyncStatus>(billing + "/azure-costs/sync")])
    return <PortalShell variant="admin" active="billing" me={scope.me} customers={scope.customers} hasCustomers={scope.hasCustomers} customerId={scope.customer?.id} unavailableId={scope.unavailableId}>
      <AzureUsage initial={sync.data} />
    </PortalShell>
  }
  if (query.tab === "invoices") {
    const loading = loadPartnerScope(query.customerId)
    // Only the billed cost view needs the customer before it reads its data. The other views load at the same time.
    const [scope, view] = await Promise.all([loading, loadInvoiceView(query, query.view === "history" ? (await loading).customer?.id : undefined)])
    return <PortalShell variant="admin" active="billing" me={scope.me} customers={scope.customers} hasCustomers={scope.hasCustomers} customerId={scope.customer?.id} unavailableId={scope.unavailableId}>
      <PartnerInvoicesPage {...view} />
    </PortalShell>
  }
  const [{ me, customers, hasCustomers, customer: selected, problem, unavailableId }, lists] = await Promise.all([
    loadPartnerScope(query.customerId),
    loadOptionalJson<Lists>(billing + "/lists"),
  ])
  const [price, estimate] = selected ? await Promise.all([
    loadOptionalJson<Customer>(billing + "/customers/" + selected.id),
    loadOptionalJson<Estimate<AdminLine>>(`${billing}/customers/${selected.id}/estimate`),
  ]) : []
  return <PortalShell variant="admin" active="billing" me={me} customers={customers} hasCustomers={hasCustomers} customerId={selected?.id} unavailableId={unavailableId}>
    {problem !== "failed" && (!selected || price?.data) ? <AdminBilling hasCustomers={hasCustomers} lists={lists.data} customer={price?.data ?? undefined} unavailableId={unavailableId} estimate={estimate?.data} />
      : <div className="empty-panel" role="alert">Billing could not be loaded. Reload this page to try again.</div>}
  </PortalShell>
}
