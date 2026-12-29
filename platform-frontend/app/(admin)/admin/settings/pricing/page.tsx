import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import { CustomerPricing } from "@/components/billing/PricingSettings"
import { safeAuth } from "@/lib/auth"
import { billing, type Customer, type Settings } from "@/lib/billing"
import { hasPartnerAdminRole } from "@/lib/client-secrets/access.mjs"
import { loadOptionalJson } from "@/lib/overview-loader"
import { loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"

export default async function PricingPage(props: PartnerPageProps) {
  const session = await safeAuth()
  if (!session) redirect("/login")
  if (!hasPartnerAdminRole(session.user?.roles)) redirect("/dashboard")
  const [shell, settings, customers] = await Promise.all([
    loadPartnerShell(props), loadOptionalJson<Settings>(billing + "/settings"), loadOptionalJson<Customer[]>(billing + "/customers"),
  ])
  return <PortalShell variant="admin" active="settings" {...shell}>
    {settings.data && customers.data ? <CustomerPricing key={shell.customerId} settings={settings.data} customers={customers.data} /> : <div className="empty-panel" role="alert">Pricing settings are unavailable. Reload the page to try again.</div>}
  </PortalShell>
}
