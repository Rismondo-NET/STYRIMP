import AdminCustomersPage from "@/components/AdminCustomersPage"
import PortalShell from "@/components/PortalShell"
import { requirePageSession } from "@/lib/page-session"
import { billing, type Customer } from "@/lib/billing"
import { loadOptionalJson } from "@/lib/overview-loader"
import { loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"
import { redirect } from "next/navigation"

export const dynamic = "force-dynamic"
export const metadata = { title: "Customers" }

export default async function CustomersAdminPage(props: PartnerPageProps) {
  const session = await requirePageSession("admin")
  if (!session.user?.roles?.includes("Partner.Admin")) redirect("/dashboard")

  const [shell, pricing] = await Promise.all([loadPartnerShell(props), loadOptionalJson<Customer[]>(billing + "/customers")])
  return <PortalShell variant="admin" active="customers" {...shell}>
    <AdminCustomersPage key={shell.me.userId} userId={shell.me.userId} customerId={shell.customerId} customers={shell.customers} customersUnavailable={shell.customersUnavailable} pricing={pricing.data} />
  </PortalShell>
}
