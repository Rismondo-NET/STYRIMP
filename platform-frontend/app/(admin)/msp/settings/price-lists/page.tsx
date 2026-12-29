import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import { PriceLists } from "@/components/billing/PricingSettings"
import { requirePageSession } from "@/lib/page-session"
import { billing, type Lists, type Settings } from "@/lib/billing"
import { hasPartnerAdminRole } from "@/lib/client-secrets/access.mjs"
import { loadOptionalJson } from "@/lib/overview-loader"
import { loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"
export const metadata = { title: "Price lists" }

export default async function PriceListsPage(props: PartnerPageProps) {
  const session = await requirePageSession("admin")
  if (!hasPartnerAdminRole(session.user?.roles)) redirect("/dashboard")
  const [shell, settings, lists] = await Promise.all([
    loadPartnerShell(props), loadOptionalJson<Settings>(billing + "/settings"), loadOptionalJson<Lists>(billing + "/lists"),
  ])
  return <PortalShell variant="admin" active="settings" {...shell}>
    {settings.data && lists.data ? <PriceLists settings={settings.data} lists={lists.data} /> : <div className="empty-panel" role="alert">Price lists are unavailable. Reload the page to try again.</div>}
  </PortalShell>
}
