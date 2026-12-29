import { notFound } from "next/navigation"
import { previewScope } from "@/components/preview/fixtures"
import PortalShell from "@/components/PortalShell"
import PlatformCertificate from "@/components/PlatformCertificate"
import { buildClientSecretsFixture } from "@/components/preview/client-secrets-request"

export const dynamic = "force-dynamic"

export default async function Preview({ searchParams }: { searchParams: Promise<{ state?: string; customerId?: string }> }) {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  const { state, customerId } = await searchParams
  const referenceTime = Date.parse("2026-12-27T08:00:00Z")
  const day = (offset: number) => new Date(referenceTime + offset * 86_400_000).toISOString()
  return <PortalShell {...previewScope(customerId)} preview previewClientSecrets={buildClientSecretsFixture()} variant="admin" active="settings"
    me={{ displayName: "Partner administrator", roles: ["Partner.Admin"] }}>
    <PlatformCertificate preview referenceTime={referenceTime} initial={{
      issuer: state === "internal" ? "CN=Example Local Authority" : "CN=Example Issuing CA", automatic: state === "internal", message: null,
      certificate: { dnsNames: ["console.example.test", "access.example.test"], fingerprint: "ae182f79".repeat(8), notAfter: day(state === "warning" ? 12 : state === "internal" ? 0.5 : 85) },
      deployment: { state: state === "failed" ? "failed" : "installed", code: state === "failed" ? "RESTORE_FAILED" : "", updatedAt: day(-5), fingerprint: (state === "internal" ? "bc41d07e" : "ae182f79").repeat(8), deploymentId: "8bf081af-523e-4d8b-bc2f-000000000001" },
      credentials: [],
    }} />
  </PortalShell>
}
