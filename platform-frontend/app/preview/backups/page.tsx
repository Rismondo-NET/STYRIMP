import { notFound } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import PlatformBackups from "@/components/PlatformBackups"
import { buildClientSecretsFixture } from "@/components/preview/client-secrets-request"

export const dynamic = "force-dynamic"

export default async function Preview({ searchParams }: { searchParams: Promise<{ state?: string }> }) {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  const { state } = await searchParams
  const at = "2026-12-27T02:00:00Z"
  const backups = state === "empty" ? [] : [{ at, sizeBytes: 211000000, verified: true },
    { at: "2026-12-26T02:00:00Z", sizeBytes: 181000000, verified: false }]
  return <PortalShell preview previewClientSecrets={buildClientSecretsFixture()} variant="admin" active="settings"
    me={{ displayName: "Partner administrator", roles: ["Partner.Admin"] }}>
    <PlatformBackups preview initial={{ values: { enabled: state === "enabled", time: "03:00", keep: 14 },
      revision: "preview", pending: false, freeBytes: state === "low" ? 102400 : 5600000000, lowSpace: state === "low",
      lastResult: null, lastRun: backups.length ? { requestId: "preview", at, state: "verified" } : null,
      backups, total: backups.length }} />
  </PortalShell>
}
