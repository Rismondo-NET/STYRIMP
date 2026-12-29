import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import ApiAccess from "@/components/ApiAccess"
import { requirePageSession } from "@/lib/page-session"
import { hasPartnerAdminRole } from "@/lib/client-secrets/access.mjs"
import { fetchInternalJson } from "@/lib/internal-api"
import type { CertificateCredential } from "@/lib/certificate"
import { loadDirectory, loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"
export const metadata = { title: "API access" }

export default async function ApiAccessPage(props: PartnerPageProps) {
  const session = await requirePageSession("admin")
  if (!hasPartnerAdminRole(session.user?.roles)) redirect("/dashboard")
  const [shell, directory, credentials] = await Promise.all([
    loadPartnerShell(props), loadDirectory(),
    fetchInternalJson<CertificateCredential[]>("/api/v1/admin/certificate/credentials").catch(() => null),
  ])
  return <PortalShell variant="admin" active="settings" {...shell}>
    <ApiAccess initial={credentials} customers={directory.data} />
  </PortalShell>
}
