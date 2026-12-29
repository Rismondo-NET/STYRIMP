import { redirect } from "next/navigation"
import PartnerCenterCustomers from "@/components/PartnerCenterCustomers"
import PortalShell from "@/components/PortalShell"
import { safeAuth } from "@/lib/auth"
import { loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"

export default async function PartnerCenterCustomersPage(props: PartnerPageProps) {
  const session = await safeAuth()
  if (!session) redirect("/login")
  if (!session.user?.roles?.includes("Partner.Admin")) redirect("/dashboard")

  const shell = await loadPartnerShell(props)
  return <PortalShell variant="admin" active="customers" {...shell}>
    <PartnerCenterCustomers key={shell.me.userId} userId={shell.me.userId} />
  </PortalShell>
}
