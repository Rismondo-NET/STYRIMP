import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import Notifications from "@/components/Notifications"
import { requirePageSession } from "@/lib/page-session"
import { hasPartnerAdminRole } from "@/lib/client-secrets/access.mjs"
import { fetchInternalJson } from "@/lib/internal-api"
import { notificationPath, type NotificationSettings } from "@/lib/notifications"
import { loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"
export const metadata = { title: "Notifications" }

export default async function NotificationsPage(props: PartnerPageProps) {
  const session = await requirePageSession("admin")
  if (!hasPartnerAdminRole(session.user?.roles)) redirect("/dashboard")
  const [shell, settings] = await Promise.all([
    loadPartnerShell(props),
    fetchInternalJson<NotificationSettings>(notificationPath).catch(() => null),
  ])
  return <PortalShell variant="admin" active="settings" {...shell}>
    <Notifications initial={settings} />
  </PortalShell>
}
