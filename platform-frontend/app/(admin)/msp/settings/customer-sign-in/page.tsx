import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import CustomerSignIn from "@/components/access/CustomerSignIn"
import { fetchInternalJson } from "@/lib/internal-api"
import { customerRedirects, generalPath, type GeneralStatus } from "@/lib/general-settings"
import type { ClientSecretsResponse } from "@/types/client-secrets"
import { safeAuth } from "@/lib/auth"
import { loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"

export default async function Page(props: PartnerPageProps) {
  const session = await safeAuth()
  if (!session) redirect("/login")
  if (!session.user?.roles?.includes("Partner.Admin")) redirect("/dashboard")
  const [shell, secrets, general] = await Promise.all([
    loadPartnerShell(props),
    fetchInternalJson<ClientSecretsResponse>("/api/v1/admin/client-secrets").catch(() => null),
    fetchInternalJson<GeneralStatus>(generalPath).catch(() => null),
  ])
  return <PortalShell variant="admin" active="settings" {...shell}>
    <CustomerSignIn initial={secrets} redirects={customerRedirects(general)} />
  </PortalShell>
}
