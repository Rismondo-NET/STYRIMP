import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import AccessRecovery from "@/components/AccessRecovery"
import { safeAuth } from "@/lib/auth"
import { loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"

export default async function RecoveryPage(props: PartnerPageProps) {
  const session = await safeAuth()
  if (!session) redirect("/login")
  if (!session.user?.roles?.includes("Partner.Admin")) redirect("/dashboard")
  return <PortalShell variant="admin" active="settings" {...await loadPartnerShell(props)}>
    <AccessRecovery />
  </PortalShell>
}
