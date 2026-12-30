import { notFound } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import AccessPreview from "@/components/preview/AccessPreview"
import { previewScope } from "@/components/preview/fixtures"
import { buildClientSecretsFixture } from "@/components/preview/client-secrets-request"

export const dynamic = "force-dynamic"

export default async function Preview({ searchParams }: { searchParams: Promise<{ customerId?: string; mode?: string }> }) {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  const { customerId, mode = "ready" } = await searchParams
  const scope = previewScope(customerId === "all" ? undefined : customerId)
  return <PortalShell {...scope} allCustomers preview previewClientSecrets={buildClientSecretsFixture()} variant="admin" active="settings"
    me={{ displayName: "Partner administrator", roles: ["Partner.Admin"] }}>
    <AccessPreview key={mode} mode={mode} settings guests customerId={customerId === "all" ? undefined : customerId} />
  </PortalShell>
}
