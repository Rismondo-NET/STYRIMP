import { redirect } from "next/navigation"
import CustomerUnavailable from "@/components/CustomerUnavailable"
import { manualSteps } from "@/lib/change-request-steps"
import PortalShell from "@/components/PortalShell"
import ChangeRequestsPage from "@/components/change-requests/ChangeRequestsPage"
import { requirePageSession } from "@/lib/page-session"
import { loadPartnerShell } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"
export const metadata = { title: "Change requests" }

export default async function AdminChangeRequestsRoute(props: {
  searchParams: Promise<{ customerId?: string | string[]; status?: string; search?: string; kind?: string }>
}) {
  const session = await requirePageSession("admin")
  if (!session.user?.roles?.includes("Partner.Admin")) redirect("/dashboard")

  const shell = await loadPartnerShell(props, { allCustomers: true })
  const { customerId, customers, me, unavailableId, customersUnavailable } = shell
  const customer = customers.find(item => item.id === customerId)
  if (customersUnavailable || unavailableId || !shell.hasCustomers || (customerId && !customer)) {
    return <PortalShell variant="admin" active="changes" allCustomers {...shell} title="Change requests">
      <CustomerUnavailable problem={customersUnavailable ? "failed" : shell.hasCustomers ? "unknown" : "empty"} canAdd />
    </PortalShell>
  }
  if (customer && customer.status !== "active") {
    return <PortalShell variant="admin" active="changes" allCustomers {...shell} title="Change requests">
      <div className="empty-panel">Change requests are unavailable for this customer. Choose an active customer to view them.</div>
    </PortalShell>
  }
  const query = await props.searchParams
  return <PortalShell variant="admin" active="changes" allCustomers {...shell}>
    <ChangeRequestsPage key={customer?.id ?? "all"} userId={me.userId} audience="admin" guides={manualSteps} customerId={customer?.id} initial={query} />
  </PortalShell>
}
