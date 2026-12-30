import { notFound } from "next/navigation"
import AccessRecovery from "@/components/AccessRecovery"
import PortalShell from "@/components/PortalShell"
import { previewScope } from "@/components/preview/fixtures"
import { buildClientSecretsFixture } from "@/components/preview/client-secrets-request"
import type { Recovery } from "@/lib/access-recovery"

export const dynamic = "force-dynamic"

export default async function Preview({ searchParams }: { searchParams: Promise<{ scene?: string }> }) {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  const { scene = "unmatched" } = await searchParams
  const customers = ["Sample Workshop", "Example Studio", "Example Services"].map((name, i) => {
    const tenantId = `00000000-0000-4000-8000-00000000000${i}`
    return { id: tenantId, name, tenantId, status: i === 2 ? "suspended" : "active", portalSignInEnabled: i !== 2,
      allowedModules: ["autopilot", "licenses"], disabledModules: i === 2 ? ["licenses"] : [], fingerprint: String(i),
      people: [{ id: "person", tenantId, displayName: "Sample account", email: "person@example.test", objectId: "00000000-0000-4000-8000-000000000010",
        status: i === 2 ? "Revoked" : "Approved", role: i === 2 ? null : "Customer.Viewer", mayRequestChanges: i !== 2, guestBlocked: false, guestKey: null, guestHomeTenant: null, userId: "account" }],
      guests: [{ id: "guest", displayName: "Example guest", email: "guest@example.test", entraOid: "00000000-0000-4000-8000-000000000011", homeTenantId: tenantId }] }
  })
  const data: Recovery = { state: scene === "none" ? "none" : scene === "waiting" ? "waiting" : "held",
    since: scene === "none" ? null : "2026-01-01T08:42:00Z", reason: scene === "none" ? null : "Restored backup",
    recordApplied: !["missing", "check", "empty-missing"].includes(scene), needsCheck: ["check", "waiting"].includes(scene),
    unmatched: ["unmatched", "changed"].includes(scene) ? [customers[0].tenantId + " person 00000000-0000-4000-8000-000000000012 guest 00000000-0000-4000-8000-000000000013"] : [],
    total: scene.startsWith("empty") ? 0 : customers.length, customers: scene === "none" || scene.startsWith("empty") ? [] : customers, revision: "sample" }
  return <PortalShell {...previewScope()} preview previewClientSecrets={buildClientSecretsFixture()} variant="admin" active="settings"
    me={{ displayName: "Partner administrator", roles: ["Partner.Admin"] }}>
    <AccessRecovery preview={{ scene, data }} />
  </PortalShell>
}
