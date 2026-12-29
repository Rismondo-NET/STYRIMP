import { redirect } from "next/navigation"
import SettingsNav from "@/components/SettingsNav"
import PortalShell from "@/components/PortalShell"
import ClientSecretsPage from "@/components/client-secrets/ClientSecretsPage"
import { requirePageSession } from "@/lib/page-session"
import { hasPartnerAdminRole } from "@/lib/client-secrets/access.mjs"
import { fetchInternalJson } from "@/lib/internal-api"
import { loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"
import type { ClientSecretsResponse } from "@/types/client-secrets"

export const dynamic = "force-dynamic"
export const metadata = { title: "Client secrets" }

export default async function ClientSecretsAdminPage(props: PartnerPageProps) {
  const session = await requirePageSession("admin")
  if (!hasPartnerAdminRole(session.user?.roles)) redirect("/dashboard")

  const shell = await loadPartnerShell(props)
  const status = await fetchInternalJson<ClientSecretsResponse>("/api/v1/admin/client-secrets")

  return (
    <PortalShell
      variant="admin"
      active="settings"
      title="Client secrets"
      subtitle="Partner admins can replace client secrets. Every change is audited."
      {...shell}
    >
      <SettingsNav active="clientSecrets" />
      <ClientSecretsPage initialStatus={status} />
    </PortalShell>
  )
}
