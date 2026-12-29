import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import FlytimpSettings from "@/components/FlytimpSettings"
import { safeAuth } from "@/lib/auth"
import { hasPartnerAdminRole } from "@/lib/client-secrets/access.mjs"
import { loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"

export default async function FlytimpPage(props: PartnerPageProps) {
  const session = await safeAuth()
  if (!session) redirect("/login")
  if (!hasPartnerAdminRole(session.user?.roles)) redirect("/dashboard")
  const shell = await loadPartnerShell(props)
  return <PortalShell variant="admin" active="settings" {...shell}>
    <FlytimpSettings userId={shell.me.userId} />
  </PortalShell>
}
