import { redirect } from "next/navigation"
import ActivityPage from "@/components/ActivityPage"
import CustomerUnavailable from "@/components/CustomerUnavailable"
import PortalShell from "@/components/PortalShell"
import { requirePageSession } from "@/lib/page-session"
import { loadPartnerShell } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"
export const metadata = { title: "Activity" }

export default async function AdminActivityRoute({ searchParams }: {
  searchParams: Promise<{ customerId?: string | string[] }>
}) {
  const session = await requirePageSession("admin")
  if (!session.user?.roles?.some((role) => role === "Partner.Admin" || role === "Partner.DeviceOperator")) redirect("/dashboard")

  const shell = await loadPartnerShell({ searchParams }, { allCustomers: true })
  if (shell.unavailableId) return <PortalShell variant="admin" active="activity" allCustomers {...shell} title="Activity">
    <CustomerUnavailable problem={shell.customersUnavailable ? "failed" : "unknown"} canAdd={shell.me.roles.includes("Partner.Admin")} />
  </PortalShell>
  return <PortalShell variant="admin" active="activity" allCustomers {...shell}>
    <ActivityPage variant="admin" customerId={shell.customerId} roles={shell.me.roles} customersUnavailable={shell.customersUnavailable} />
  </PortalShell>
}
