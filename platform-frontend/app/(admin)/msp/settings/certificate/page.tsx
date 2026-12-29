import { redirect } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import PlatformCertificate from "@/components/PlatformCertificate"
import { requirePageSession } from "@/lib/page-session"
import { hasPartnerAdminRole } from "@/lib/client-secrets/access.mjs"
import { fetchInternalJson } from "@/lib/internal-api"
import type { CertificateSettings } from "@/lib/certificate"
import { loadPartnerShell, type PartnerPageProps } from "@/lib/partner-scope"

export const dynamic = "force-dynamic"
export const metadata = { title: "Certificate" }

export default async function CertificatePage(props: PartnerPageProps) {
  const session = await requirePageSession("admin")
  if (!hasPartnerAdminRole(session.user?.roles)) redirect("/dashboard")
  const [shell, status] = await Promise.all([
    loadPartnerShell(props),
    fetchInternalJson<CertificateSettings>("/api/v1/admin/certificate").catch(() => null),
  ])
  return <PortalShell variant="admin" active="settings" {...shell}>
    <PlatformCertificate initial={status} />
  </PortalShell>
}
