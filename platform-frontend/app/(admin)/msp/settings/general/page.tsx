import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import GeneralSettings from "@/components/GeneralSettings"
import { requirePageSession } from "@/lib/page-session"
import { hasPartnerAdminRole } from "@/lib/client-secrets/access.mjs"
import { fetchInternalJson } from "@/lib/internal-api"
import type { GeneralStatus } from "@/lib/general-settings"
import { loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"
export const metadata = { title: "General" }

export default async function GeneralPage(props: PartnerPageProps) {
  const session = await requirePageSession("admin")
  if (!hasPartnerAdminRole(session.user?.roles)) redirect("/dashboard")
  const [shell, status] = await Promise.all([
    loadPartnerShell(props),
    fetchInternalJson<GeneralStatus>("/api/v1/admin/general").catch(() => null),
  ])
  return <PortalShell variant="admin" active="settings" {...shell}>
    <GeneralSettings initial={status} />
  </PortalShell>
}
