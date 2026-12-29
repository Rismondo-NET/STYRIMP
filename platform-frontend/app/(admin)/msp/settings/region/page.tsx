import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import RegionSettings from "@/components/billing/RegionSettings"
import { requirePageSession } from "@/lib/page-session"
import { billing, type Settings } from "@/lib/billing"
import { hasPartnerAdminRole } from "@/lib/client-secrets/access.mjs"
import { loadOptionalJson } from "@/lib/overview-loader"
import { loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"
export const metadata = { title: "Region" }

export default async function RegionPage(props: PartnerPageProps) {
  const session = await requirePageSession("admin")
  if (!hasPartnerAdminRole(session.user?.roles)) redirect("/dashboard")
  const [shell, settings] = await Promise.all([loadPartnerShell(props), loadOptionalJson<Settings>(billing + "/settings")])
  return <PortalShell variant="admin" active="settings" {...shell}>
    {settings.data ? <RegionSettings settings={settings.data} /> : <div className="empty-panel" role="alert">Region settings are unavailable. Reload the page to try again.</div>}
  </PortalShell>
}
