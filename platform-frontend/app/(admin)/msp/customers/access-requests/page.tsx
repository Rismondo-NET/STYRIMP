import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import AccessRequests from "@/components/access/AccessRequests"
import { safeAuth } from "@/lib/auth"
import { loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"

export default async function Page(props: PartnerPageProps) {
  const session = await safeAuth()
  if (!session) redirect("/login")
  if (!session.user?.roles?.includes("Partner.Admin")) redirect("/dashboard")
  const shell = await loadPartnerShell(props, { allCustomers: true })
  return <PortalShell variant="admin" active="customers" allCustomers {...shell}>
    <AccessRequests key={shell.customerId} userId={shell.me.userId} customerId={shell.customerId} unavailable={Boolean(shell.unavailableId)} />
  </PortalShell>
}
