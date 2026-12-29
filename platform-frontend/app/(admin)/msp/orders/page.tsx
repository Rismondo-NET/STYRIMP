import { redirect } from "next/navigation"
import CustomerUnavailable from "@/components/CustomerUnavailable"
import PortalShell from "@/components/PortalShell"
import OrdersPage from "@/components/licenses/OrdersPage"
import { requirePageSession } from "@/lib/page-session"
import { buildLinks, canOrderLicenses } from "@/lib/navigation"
import { loadPartnerShell } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"
export const metadata = { title: "Orders" }

export default async function AdminOrdersRoute(props: {
  searchParams: Promise<{ customerId?: string | string[]; requestId?: string }>
}) {
  const session = await requirePageSession("admin")
  if (!session.user?.roles?.includes("Partner.Admin")) redirect("/dashboard")

  const shell = await loadPartnerShell(props, { allCustomers: true })
  const { customerId, customers, me, unavailableId, customersUnavailable } = shell
  const customer = customers.find(item => item.id === customerId)
  if (customersUnavailable || unavailableId || !shell.hasCustomers || (customerId && !customer)) {
    return <PortalShell variant="admin" active="orders" allCustomers {...shell} title="Orders">
      <CustomerUnavailable problem={customersUnavailable ? "failed" : shell.hasCustomers ? "unknown" : "empty"} canAdd />
    </PortalShell>
  }

  const { requestId } = await props.searchParams
  if (!customer) {
    // A damaged link still opens the list.
    const linked = requestId && /^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i.test(requestId) ? requestId : undefined
    return <PortalShell variant="admin" active="orders" allCustomers {...shell}>
      <OrdersPage userId={me.userId} key={`all:${linked}`} audience="admin" allCustomers
        requestId={linked} />
    </PortalShell>
  }

  if (customer.status !== "active") {
    return <PortalShell variant="admin" active="orders" allCustomers {...shell} title="Orders">
      <div className="empty-panel">Orders are unavailable for this customer. Choose an active customer to view requests.</div>
    </PortalShell>
  }

  const canOrder = canOrderLicenses({
    roles: me.roles, licensesEnabled: true, commerceMode: customer.licensesCommerceMode,
  })
  return <PortalShell variant="admin" active="orders" allCustomers {...shell}>
    <OrdersPage userId={me.userId} key={`${customer.id}:${requestId}`} audience="admin" customerId={customer.id}
      requestId={requestId}
      newOrderHref={canOrder ? buildLinks({ variant: "admin", roles: me.roles, customerId }).licenses : undefined} />
  </PortalShell>
}
