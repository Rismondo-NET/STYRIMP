import { notFound } from "next/navigation"
import { previewScope } from "@/components/preview/fixtures"
import PortalShell from "@/components/PortalShell"
import ApiAccess from "@/components/ApiAccess"
import { buildClientSecretsFixture } from "@/components/preview/client-secrets-request"

export const dynamic = "force-dynamic"

export default async function Preview({ searchParams }: { searchParams: Promise<{ customerId?: string }> }) {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  const referenceTime = Date.parse("2026-12-27T08:00:00Z")
  const day = (offset: number) => new Date(referenceTime + offset * 86_400_000).toISOString()
  const { customerId } = await searchParams
  return <PortalShell {...previewScope(customerId)} preview previewClientSecrets={buildClientSecretsFixture()} variant="admin" active="settings"
    me={{ displayName: "Partner administrator", roles: ["Partner.Admin"] }}>
    <ApiAccess preview referenceTime={referenceTime} customers={[
      { id: "north", name: "Example North", tenantId: "00000000-0000-4000-8000-000000000001" }, { id: "south", name: "Example South", tenantId: "00000000-0000-4000-8000-000000000002" }, { id: "west", name: "Example West", tenantId: "00000000-0000-4000-8000-000000000003" },
    ]} initial={[
      { id: "active", name: "VERNIMP", canRead: true, canWrite: true, actions: [], customerIds: null, expiresAt: null, lastUsedAt: day(-1), revokedAt: null },
      { id: "dated", name: "Monitoring", canRead: false, canWrite: false,
        actions: ["devices:read", "activity:read", "platform:read"], customerIds: ["north", "south"], expiresAt: day(80), lastUsedAt: null, revokedAt: null },
      { id: "revoked", name: "First test", canRead: false, canWrite: false, actions: ["customers:read"], customerIds: null, expiresAt: day(12), lastUsedAt: day(-2), revokedAt: day(-1) },
    ]} />
  </PortalShell>
}
