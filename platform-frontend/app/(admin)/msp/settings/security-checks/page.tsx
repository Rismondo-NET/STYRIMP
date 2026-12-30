import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import SecurityChecks, { type SecurityCheck } from "@/components/SecurityChecks"
import { requirePageSession } from "@/lib/page-session"
import { hasPartnerAdminRole } from "@/lib/client-secrets/access.mjs"
import { fetchInternalJson } from "@/lib/internal-api"
import { loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"
export const metadata = { title: "Security checks" }

export default async function SecurityChecksPage(props: PartnerPageProps) {
  const session = await requirePageSession("admin")
  if (!hasPartnerAdminRole(session.user?.roles)) redirect("/dashboard")
  const [shell, status] = await Promise.all([
    loadPartnerShell(props),
    fetchInternalJson<SecurityCheck[]>("/api/v1/admin/security-checks").catch(() => null),
  ])
  return <PortalShell variant="admin" active="settings" {...shell}>
    <SecurityChecks initial={status} />
  </PortalShell>
}
