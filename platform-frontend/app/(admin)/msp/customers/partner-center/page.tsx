import { redirect } from "next/navigation"
import PartnerCenterCustomers from "@/components/PartnerCenterCustomers"
import PortalShell from "@/components/PortalShell"
import { requirePageSession } from "@/lib/page-session"
import { loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"
export const metadata = { title: "Partner Center customers" }

export default async function PartnerCenterCustomersPage(props: PartnerPageProps) {
  const session = await requirePageSession("admin")
  if (!session.user?.roles?.includes("Partner.Admin")) redirect("/dashboard")

  const shell = await loadPartnerShell(props)
  return <PortalShell variant="admin" active="customers" {...shell}>
    <PartnerCenterCustomers key={shell.me.userId} userId={shell.me.userId} />
  </PortalShell>
}
