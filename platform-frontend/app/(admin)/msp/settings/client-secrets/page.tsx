import { customerRedirects, generalPath, type GeneralStatus } from "@/lib/general-settings"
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
export const metadata = { title: "App registrations" }

export default async function ClientSecretsAdminPage(props: PartnerPageProps) {
  const session = await requirePageSession("admin")
  if (!hasPartnerAdminRole(session.user?.roles)) redirect("/dashboard")

  const shell = await loadPartnerShell(props)
  const [status, general] = await Promise.all([
    fetchInternalJson<ClientSecretsResponse>("/api/v1/admin/client-secrets?access=true"),
    fetchInternalJson<GeneralStatus>(generalPath).catch(() => null),
  ])

  const params = await props.searchParams
  const trialFailed = "trial" in params && params.trial === "failed" &&
    !status.credentials.find(item => item.key === "AZURE_AD_CLIENT_SECRET")?.replacement?.trialError
  const missingHosts = []
  if (!general?.values?.externalHostname) missingHosts.push("external")
  if (!general?.values?.customerHostname) missingHosts.push("customer")

  return (
    <PortalShell
      variant="admin"
      active="settings"
      title="App registrations"
      subtitle="These are suggested Entra names. Existing apps keep their names, IDs and assignments."
      {...shell}
    >
      <SettingsNav active="clientSecrets" />
      {trialFailed && <p role="alert" className="notice-banner notice-banner-error">The trial could not be confirmed. Review the current staff app and start another trial.</p>}
      <ClientSecretsPage missingHosts={missingHosts} initialStatus={status} signedInAt={session.user.signedInAt} staffRedirects={customerRedirects(general, true)} portalRedirects={customerRedirects(general)} />
    </PortalShell>
  )
}
