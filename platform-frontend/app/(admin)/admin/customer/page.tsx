import CustomerPage, { type SyncSchedule } from "@/components/CustomerPage"
import CustomerUnavailable from "@/components/CustomerUnavailable"
import PortalShell from "@/components/PortalShell"
import { safeAuth } from "@/lib/auth"
import { billing, type Customer, type Settings } from "@/lib/billing"
import { loadOptionalJson } from "@/lib/overview-loader"
import { loadPartnerScope, type PartnerPageProps } from "@/lib/partner-scope"
import type { CustomerDetail } from "@/types/customers"
import { redirect } from "next/navigation"

export const dynamic = "force-dynamic"

export default async function CustomerAdminPage({ searchParams }: PartnerPageProps) {
  const session = await safeAuth()
  if (!session) redirect("/login")
  if (!session.user?.roles?.includes("Partner.Admin")) redirect("/dashboard")

  const { me, customers, customer, problem, unavailableId } = await loadPartnerScope((await searchParams).customerId)
  const [detail, settings, prices, schedule] = customer ? await Promise.all([
    loadOptionalJson<CustomerDetail>(`/api/admin/customers/${customer.id}`),
    loadOptionalJson<Settings>(billing + "/settings"),
    loadOptionalJson<Customer[]>(billing + "/customers"),
    loadOptionalJson<SyncSchedule>("/api/v1/admin/licenses/sync/schedule"),
  ]) : []
  const price = prices?.data?.find((item) => item.id === customer?.id)
  return <PortalShell variant="admin" active="customers" me={me} customers={customers} customerId={customer?.id} unavailableId={unavailableId} title={detail?.data ? undefined : "Customer"}>
    {!customer ? <CustomerUnavailable problem={problem} canAdd />
      : detail?.data ? <CustomerPage key={customer.id} detail={detail.data} schedule={schedule?.data ?? null}
        pricing={settings?.data && price ? { settings: settings.data, customer: price } : null} />
      : <div className="empty-panel" role="alert">This customer could not be loaded. Reload the page to try again.</div>}
  </PortalShell>
}
