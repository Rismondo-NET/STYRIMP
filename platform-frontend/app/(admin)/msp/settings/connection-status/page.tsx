import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import ConnectionStatus from "@/components/ConnectionStatus"
import { requirePageSession } from "@/lib/page-session"
import { hasPartnerAdminRole } from "@/lib/client-secrets/access.mjs"
import { fetchInternalJson } from "@/lib/internal-api"
import { loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"
import { statusPath, type ConnectionReport } from "@/lib/connection-status"

export const dynamic = "force-dynamic"
export const metadata = { title: "Connection status" }

export default async function ConnectionStatusPage(props: PartnerPageProps) {
  const session = await requirePageSession("admin")
  if (!hasPartnerAdminRole(session.user?.roles)) redirect("/dashboard")
  const [shell, report] = await Promise.all([
    loadPartnerShell(props),
    fetchInternalJson<ConnectionReport>(statusPath).catch(() => null),
  ])
  return <PortalShell variant="admin" active="settings" {...shell}>
    <ConnectionStatus initial={report} />
  </PortalShell>
}
