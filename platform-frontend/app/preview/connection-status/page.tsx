import { notFound } from "next/navigation"
import PortalShell from "@/components/PortalShell"
import ConnectionStatus from "@/components/ConnectionStatus"
import { buildClientSecretsFixture } from "@/components/preview/client-secrets-request"
import type { ConnectionReport } from "@/lib/connection-status"

export const dynamic = "force-dynamic"

const report: ConnectionReport = {
  readAt: "2026-12-30T09:00:00Z",
  rows: [
    { name: "Partner Center licenses", destination: "customers", status: {
      state: "Needs attention", lastSuccessAt: "2026-12-30T08:30:00Z", reason: "4 customers · Needs attention (2) · Working (2)",
      nextStep: "Open a customer and review license sync.", total: 4, affectedCount: 2,
      affected: [{ name: "Example North", reason: "The latest sync failed." }, { name: "Example South", reason: "The last sync was over 6 hours ago." }],
    } },
    { name: "Console certificate", destination: "certificate", status: {
      state: "Not verified", lastSuccessAt: null, reason: "The console certificate could not be verified.",
      nextStep: "Open Certificate to check the listener and expiry.",
    } },
    { name: "Azure usage", destination: "usage", status: {
      state: "Waiting", lastSuccessAt: null, reason: "A sync is queued or in progress.", nextStep: "Wait for the sync to finish and refresh the list.",
    } },
    { name: "Background jobs", destination: "general", status: {
      state: "Working", lastSuccessAt: "2026-12-30T08:59:55Z", reason: "The job server reported a recent heartbeat.",
      nextStep: "Review the background job setting if scheduled work stops.",
    } },
    { name: "Accounting", destination: "accounting", status: {
      state: "Off", lastSuccessAt: null, reason: "Accounting is turned off.", nextStep: "Enable accounting to read customer invoices.",
    } },
  ],
}

export default async function Preview({ searchParams }: { searchParams: Promise<{ state?: string }> }) {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  return <PortalShell preview previewClientSecrets={buildClientSecretsFixture()} variant="admin" active="settings"
    me={{ displayName: "Partner administrator", roles: ["Partner.Admin"] }}>
    <ConnectionStatus initial={(await searchParams).state === "error" ? null : report}
      previewResult={{ ...report, readAt: "2026-12-30T09:05:00Z" }} />
  </PortalShell>
}
