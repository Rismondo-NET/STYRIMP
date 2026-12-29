import AzureUsage, { type UsageFile } from "@/components/billing/AzureUsage"
import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import AdminBilling from "@/components/billing/AdminBilling"
import { safeAuth } from "@/lib/auth"
import { billing, type AdminLine, type Customer, type Estimate, type Lists } from "@/lib/billing"
import { hasPartnerAdminRole } from "@/lib/client-secrets/access.mjs"
import { loadPartnerScope } from "@/lib/partner-scope"
import { loadOptionalJson } from "@/lib/overview-loader"

export const dynamic = "force-dynamic"

export default async function BillingPage({ searchParams }: { searchParams: Promise<{ customerId?: string; tab?: string }> }) {
  const session = await safeAuth()
  if (!session) redirect("/login")
  if (!hasPartnerAdminRole(session.user?.roles)) redirect("/dashboard")
  const query = await searchParams
  // Links from before the move to Settings.
  const moved = query.tab === "customers" ? "pricing" : query.tab === "lists" ? "price-lists" : null
  if (moved) redirect(`/admin/settings/${moved}${query.customerId ? `?customerId=${encodeURIComponent(query.customerId)}` : ""}`)
  if (query.tab === "usage") {
    const [scope, files] = await Promise.all([loadPartnerScope(query.customerId), loadOptionalJson<UsageFile[]>(billing + "/azure-costs/uploads")])
    return <PortalShell variant="admin" active="billing" me={scope.me} customers={scope.customers} customerId={scope.customer?.id} unavailableId={scope.unavailableId}>
      <AzureUsage initial={files.data} />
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
