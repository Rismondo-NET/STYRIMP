import { redirect } from "next/navigation"
import CustomerUnavailable from "@/components/CustomerUnavailable"
import PortalShell from "@/components/PortalShell"
import OrdersPage from "@/components/licenses/OrdersPage"
import type { RequestItem } from "@/components/licenses/RequestsTable"
import { safeAuth } from "@/lib/auth"
import { buildLinks, canOrderLicenses } from "@/lib/navigation"
import { loadOptionalJson } from "@/lib/overview-loader"
import { loadPartnerShell } from "@/lib/partner-scope"
import type { LicenseSubscriptionSummaryItem } from "@/types/customers"

export const dynamic = "force-dynamic"

type PartnerRequestList = { items: RequestItem[]; finishedTruncated: boolean; finishedLimit: number }

export default async function AdminOrdersRoute(props: {
  searchParams: Promise<{ customerId?: string | string[]; requestId?: string }>
}) {
  const session = await safeAuth()
  if (!session) redirect("/login")
  if (!session.user?.roles?.includes("Partner.Admin")) redirect("/dashboard")

  const shell = await loadPartnerShell(props, { allCustomers: true })
  const { customerId, customers, me, unavailableId, customersUnavailable } = shell
  const customer = customers.find(item => item.id === customerId)
  if (customersUnavailable || unavailableId || !customers.length || (customerId && !customer)) {
    return <PortalShell variant="admin" active="orders" allCustomers {...shell} title="Orders">
      <CustomerUnavailable problem={customersUnavailable ? "failed" : customers.length ? "unknown" : "empty"} canAdd />
    </PortalShell>
  }

  const { requestId } = await props.searchParams
  if (!customer) {
    const query = requestId ? `?requestId=${encodeURIComponent(requestId)}` : ""
    const { data } = await loadOptionalJson<PartnerRequestList>(`/api/v1/admin/requests${query}`)
    return <PortalShell variant="admin" active="orders" allCustomers {...shell}>
      <OrdersPage userId={me.userId} key={`all:${requestId}`} audience="admin" allCustomers initialActions={data?.items ?? null}
        requestId={requestId} finishedLimit={data?.finishedTruncated ? data.finishedLimit : undefined} />
    </PortalShell>
  }

  if (customer.status !== "active") {
    return <PortalShell variant="admin" active="orders" allCustomers {...shell} title="Orders">
      <div className="empty-panel">Orders are unavailable for this customer. Choose an active customer to view requests.</div>
    </PortalShell>
  }

  const base = `/api/v1/admin/customers/${encodeURIComponent(customer.id)}/licenses`
  const [requests, subscriptions] = await Promise.all([
    loadOptionalJson<RequestItem[]>(`${base}/actions`),
    loadOptionalJson<LicenseSubscriptionSummaryItem[]>(`${base}/subscriptions`),
  ])
  const canOrder = canOrderLicenses({
    roles: me.roles, licensesEnabled: true, commerceMode: customer.licensesCommerceMode,
  })
  return <PortalShell variant="admin" active="orders" allCustomers {...shell}>
    <OrdersPage userId={me.userId} key={`${customer.id}:${requestId}`} audience="admin" initialActions={requests.data}
      requestId={requestId} subscriptions={subscriptions.data ?? []}
      newOrderHref={canOrder ? buildLinks({ variant: "admin", roles: me.roles, customerId }).licenses : undefined} />
  </PortalShell>
}
