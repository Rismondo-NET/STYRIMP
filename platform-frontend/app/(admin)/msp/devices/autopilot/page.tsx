import { redirect } from "next/navigation"
import AutopilotDevicesPage from "@/components/AutopilotDevicesPage"
import CustomerUnavailable from "@/components/CustomerUnavailable"
import PortalShell from "@/components/PortalShell"
import { requirePageSession } from "@/lib/page-session"
import { loadPartnerScope } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"
export const metadata = { title: "Devices" }

type PageProps = { searchParams: Promise<{ customerId?: string | string[] }> }

export default async function AdminAutopilotDevicesPage({ searchParams }: PageProps) {
  const session = await requirePageSession("admin")
  const roles = session.user?.roles ?? []
  if (!roles.includes("Partner.Admin") && !roles.includes("Partner.DeviceOperator")) redirect("/dashboard")

  const { me, customers, hasCustomers, customer, problem, unavailableId } = await loadPartnerScope((await searchParams).customerId)

  return <PortalShell variant="admin" active="devices" me={me} customerId={customer?.id} customers={customers} hasCustomers={hasCustomers} unavailableId={unavailableId} title={customer ? undefined : "Autopilot devices"}>
    {/* The key drops every selection, open form and running request of the previous customer. */}
    {customer ? <AutopilotDevicesPage key={customer.id} customerName={customer.name} mode="admin" me={me} customerId={customer.id} />
      : <CustomerUnavailable problem={problem} canAdd={roles.includes("Partner.Admin")} />}
  </PortalShell>
}
