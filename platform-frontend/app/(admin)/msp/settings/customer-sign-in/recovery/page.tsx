import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import AccessRecovery from "@/components/AccessRecovery"
import { requirePageSession } from "@/lib/page-session"
import { loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"
export const metadata = { title: "Access recovery" }

export default async function RecoveryPage(props: PartnerPageProps) {
  const session = await requirePageSession("admin")
  if (!session.user?.roles?.includes("Partner.Admin")) redirect("/dashboard")
  return <PortalShell variant="admin" active="settings" {...await loadPartnerShell(props)}>
    <AccessRecovery />
  </PortalShell>
}
