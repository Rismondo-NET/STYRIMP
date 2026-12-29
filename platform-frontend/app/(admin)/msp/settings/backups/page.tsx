import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import PlatformBackups from "@/components/PlatformBackups"
import { safeAuth } from "@/lib/auth"
import { hasPartnerAdminRole } from "@/lib/client-secrets/access.mjs"
import { fetchInternalJson } from "@/lib/internal-api"
import type { BackupStatus } from "@/lib/backups"
import { loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"

export default async function BackupsPage(props: PartnerPageProps) {
  const session = await safeAuth()
  if (!session) redirect("/login")
  if (!hasPartnerAdminRole(session.user?.roles)) redirect("/dashboard")
  const [shell, status] = await Promise.all([
    loadPartnerShell(props),
    fetchInternalJson<BackupStatus>("/api/v1/admin/backups").catch(() => null),
  ])
  return <PortalShell variant="admin" active="settings" {...shell}>
    <PlatformBackups initial={status} />
  </PortalShell>
}
