import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import AccountingSettings, { type Connection } from "@/components/AccountingSettings"
import { requirePageSession } from "@/lib/page-session"
import { hasPartnerAdminRole } from "@/lib/client-secrets/access.mjs"
import { loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"
import { loadOptionalJson } from "@/lib/overview-loader"

export const dynamic = "force-dynamic"
export const metadata = { title: "Accounting" }

export default async function AccountingPage(props: PartnerPageProps) {
  const session = await requirePageSession("admin")
  if (!hasPartnerAdminRole(session.user?.roles)) redirect("/dashboard")
  const [shell, result] = await Promise.all([loadPartnerShell(props), loadOptionalJson<Connection>("/api/v1/admin/accounting")])
  return <PortalShell variant="admin" active="settings" {...shell}>
    <AccountingSettings initial={result.data} />
  </PortalShell>
}
