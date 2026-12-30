import CustomerPage, { type SyncSchedule } from "@/components/CustomerPage"
import CustomerUnavailable from "@/components/CustomerUnavailable"
import PortalShell from "@/components/PortalShell"
import { requirePageSession } from "@/lib/page-session"
import { billing, type Customer, type Settings } from "@/lib/billing"
import { buildLinks } from "@/lib/navigation"
import { loadOptionalJson } from "@/lib/overview-loader"
import { addedNotice, type Setup } from "@/lib/partner-overview"
import { loadPartnerScope } from "@/lib/partner-scope"
import type { CustomerDetail } from "@/types/customers"
import { redirect } from "next/navigation"

export const dynamic = "force-dynamic"
export const metadata = { title: "Customer" }

export default async function CustomerAdminPage({ searchParams }: { searchParams: Promise<{ customerId?: string | string[]; added?: string }> }) {
  const session = await requirePageSession("admin")
  if (!session.user?.roles?.includes("Partner.Admin")) redirect("/dashboard")

  const { customerId, added } = await searchParams
  const { me, customers, hasCustomers, customer: selected, requestedId, problem, unavailableId } = await loadPartnerScope(customerId, false)
  const customer = requestedId ? selected : null
  const [detail, settings, prices, schedule, setup] = customer ? await Promise.all([
    loadOptionalJson<CustomerDetail>(`/api/admin/customers/${customer.id}`),
    loadOptionalJson<Settings>(billing + "/settings"),
    loadOptionalJson<Customer>(billing + "/customers/" + customer.id),
    loadOptionalJson<SyncSchedule>("/api/v1/admin/licenses/sync/schedule"),
    added === "1" ? loadOptionalJson<Setup>(`/api/v1/admin/setup?sync=${customer.id}`) : null,
  ]) : []
  const price = prices?.data
  return <PortalShell variant="admin" active="customers" me={me} hasCustomers={hasCustomers} customers={customers} customerId={customer?.id} unavailableId={unavailableId} title={detail?.data ? undefined : "Customer"}>
    {!customer ? problem === "failed" ? <CustomerUnavailable problem="failed" canAdd />
      : <div className="empty-panel" role="status">{requestedId ? "This customer is no longer available. Choose another customer." : "Choose a customer to see their settings."}{" "}
        <a className="summary-link" href={buildLinks({ variant: "admin", roles: [] }).customers}>Open Customers</a></div>
      : detail?.data ? <CustomerPage added={added === "1" && addedNotice(setup?.data, customer.id)} key={customer.id} detail={detail.data} schedule={schedule?.data ?? null}
        pricing={settings?.data && price ? { settings: settings.data, customer: price } : null} />
      : <div className="empty-panel" role="alert">This customer could not be loaded. Reload the page to try again.</div>}
  </PortalShell>
}
