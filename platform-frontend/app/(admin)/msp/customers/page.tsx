import AdminCustomersPage from "@/components/AdminCustomersPage"
import PortalShell from "@/components/PortalShell"
import { requirePageSession } from "@/lib/page-session"
import { loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"
import { redirect } from "next/navigation"

export const dynamic = "force-dynamic"
export const metadata = { title: "Customers" }

export default async function CustomersAdminPage(props: PartnerPageProps) {
  const session = await requirePageSession("admin")
  if (!session.user?.roles?.includes("Partner.Admin")) redirect("/dashboard")

  const shell = await loadPartnerShell(props)
  return <PortalShell variant="admin" active="customers" {...shell}>
    <AdminCustomersPage key={shell.me.userId} userId={shell.me.userId} customerId={shell.customerId} />
  </PortalShell>
}
