import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import PlatformUpdates from "@/components/PlatformUpdates"
import { requirePageSession } from "@/lib/page-session"
import { hasPartnerAdminRole } from "@/lib/client-secrets/access.mjs"
import { fetchInternalJson } from "@/lib/internal-api"
import type { UpdateStatus } from "@/lib/updates"
import { loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"
export const metadata = { title: "Platform updates" }

export default async function UpdatesPage(props: PartnerPageProps) {
  const session = await requirePageSession("admin")
  if (!hasPartnerAdminRole(session.user?.roles)) redirect("/dashboard")
  const [shell, status] = await Promise.all([
    loadPartnerShell(props),
    fetchInternalJson<UpdateStatus>("/api/v1/admin/updates").catch(() => null),
  ])
  return <PortalShell variant="admin" active="settings" {...shell}>
    <PlatformUpdates initial={status} />
  </PortalShell>
}
