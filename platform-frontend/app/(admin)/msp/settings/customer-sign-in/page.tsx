import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import CustomerSignIn from "@/components/access/CustomerSignIn"
import { fetchInternalJson } from "@/lib/internal-api"
import { customerRedirects, generalPath, type GeneralStatus } from "@/lib/general-settings"
import type { ClientSecretsResponse } from "@/types/client-secrets"
import { requirePageSession } from "@/lib/page-session"
import { loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"
export const metadata = { title: "Customer sign-in" }

export default async function Page(props: PartnerPageProps) {
  const session = await requirePageSession("admin")
  if (!session.user?.roles?.includes("Partner.Admin")) redirect("/dashboard")
  const [shell, secrets, general] = await Promise.all([
    loadPartnerShell(props),
    fetchInternalJson<ClientSecretsResponse>("/api/v1/admin/client-secrets").catch(() => null),
    fetchInternalJson<GeneralStatus>(generalPath).catch(() => null),
  ])
  return <PortalShell variant="admin" active="settings" {...shell}>
    <CustomerSignIn customers={shell.customers} initial={secrets} redirects={customerRedirects(general)} />
  </PortalShell>
}
