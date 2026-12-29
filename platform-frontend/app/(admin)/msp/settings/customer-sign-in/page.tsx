import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import CustomerSignIn from "@/components/access/CustomerSignIn"
import { safeAuth } from "@/lib/auth"
import { loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"

export default async function Page(props: PartnerPageProps) {
  const session = await safeAuth()
  if (!session) redirect("/login")
  if (!session.user?.roles?.includes("Partner.Admin")) redirect("/dashboard")
  const shell = await loadPartnerShell(props)
  return <PortalShell variant="admin" active="settings" {...shell}>
    <CustomerSignIn />
  </PortalShell>
}
