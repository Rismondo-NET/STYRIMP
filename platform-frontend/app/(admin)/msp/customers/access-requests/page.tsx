import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import AccessRequests from "@/components/access/AccessRequests"
import { requirePageSession } from "@/lib/page-session"
import { loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"
export const metadata = { title: "Access requests" }

export default async function Page(props: PartnerPageProps) {
  const session = await requirePageSession("admin")
  if (!session.user?.roles?.includes("Partner.Admin")) redirect("/dashboard")
  const shell = await loadPartnerShell(props, { allCustomers: true })
  return <PortalShell variant="admin" active="customers" allCustomers {...shell}>
    <AccessRequests key={shell.customerId} userId={shell.me.userId} customerId={shell.customerId} unavailable={Boolean(shell.unavailableId)} />
  </PortalShell>
}
