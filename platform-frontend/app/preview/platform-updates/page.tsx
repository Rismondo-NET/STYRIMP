import { notFound } from "next/navigation"
import { previewScope } from "@/components/preview/fixtures"
import PortalShell from "@/components/PortalShell"
import PlatformUpdates from "@/components/PlatformUpdates"
import type { UpdateStatus } from "@/lib/updates"
import { buildClientSecretsFixture } from "@/components/preview/client-secrets-request"

export const dynamic = "force-dynamic"

export default async function Preview({ searchParams }: { searchParams: Promise<{ state?: string; customerId?: string }> }) {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  const { state: query, customerId } = await searchParams
  const state = (["available", "prepared", "installing", "failed", "unconfigured", "complete"].find(s => s === query) || "current") as UpdateStatus["state"]
  const at = "2026-12-20T08:54:00Z"
  const message = state === "unconfigured" ? "Connect GitHub with a read token to receive new versions."
    : state === "failed" ? "The new version did not become ready. Ask the host administrator to check the release before retrying." : null
  const status: UpdateStatus = {
    installedVersion: state === "complete" ? "0.2.0" : "0.1.1", repository: "Rismondo-NET/STYRIMP", connected: state !== "unconfigured", state, step: state === "installing" ? "build" : null,
    tokenStored: state === "unconfigured" ? undefined : false,
    automaticChecks: true, nextCheck: "2026-12-21T03:00:00Z",
    lastCheck: state === "unconfigured" ? null : at, message,
    release: ["unconfigured", "current", "complete"].includes(state) ? null : {
      version: "0.2.0", releaseId: 42, notes: "Device search now includes the manufacturer and model.\nSubscription lists show when they were last synced.\nImproved keyboard navigation in the customer switcher.",
    },
    lastResult: state === "unconfigured" ? null : {
      action: state === "failed" || state === "complete" ? "install" : ["prepared", "installing"].includes(state) ? "prepare" : "check",
      id: "fixture", version: ["current", "available"].includes(state) ? null : "0.2.0", state, message, rolledBack: state === "failed", at,
    },
  }
  return <PortalShell {...previewScope(customerId)} preview previewClientSecrets={buildClientSecretsFixture()} variant="admin" active="settings"
    me={{ displayName: "Partner administrator", roles: ["Partner.Admin"] }}>
    <PlatformUpdates initial={status} preview />
  </PortalShell>
}
