import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import PlatformUpdates from "@/components/PlatformUpdates"
import { safeAuth } from "@/lib/auth"
import { hasPartnerAdminRole } from "@/lib/client-secrets/access.mjs"
import { fetchInternalJson } from "@/lib/internal-api"
import type { UpdateStatus } from "@/lib/updates"
import { loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"

export default async function UpdatesPage(props: PartnerPageProps) {
  const session = await safeAuth()
  if (!session) redirect("/login")
  if (!hasPartnerAdminRole(session.user?.roles)) redirect("/dashboard")
  const [shell, status] = await Promise.all([
    loadPartnerShell(props),
    fetchInternalJson<UpdateStatus>("/api/v1/admin/updates").catch(() => null),
  ])
  return <PortalShell variant="admin" active="settings" {...shell}>
    <PlatformUpdates initial={status} />
  </PortalShell>
}
