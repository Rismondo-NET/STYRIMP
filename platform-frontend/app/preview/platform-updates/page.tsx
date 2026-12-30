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
  const queryStates: Record<string, UpdateStatus["state"]> = {
    downloading: "preparing", indeterminate: "installing", offline: "installing", reloaded: "complete", rollback: "failed", backup: "failed",
  }
  const state = (Object.hasOwn(queryStates, query || "") ? queryStates[query!] :
    ["available", "prepared", "preparing", "installing", "failed", "unconfigured", "complete", "recovery"].find(s => s === query) || "current") as UpdateStatus["state"]
  const at = "2026-12-20T08:54:00Z"
  const message = state === "unconfigured" ? "Connect GitHub with a read token to receive new versions."
    : state === "recovery" ? "Automatic recovery could not finish. Ask the host administrator to resume the update over SSH."
    : query === "rollback" ? "The new version did not become ready. Ask the host administrator to check the release before retrying."
    : query === "backup" ? "The backup failed. Check free disk space and database access on the host."
    : state === "failed" ? "The new images could not be built. Check disk space and network access on the host." : null
  const release = {
    version: "0.2.0", releaseId: 42, notes: [
      "## Device search", "- Search by **manufacturer** or model.", "- Find the `Group Tag` in search results.",
      "### Keyboard navigation", "Use *Tab* to move between customers. [Read the guide](https://docs.example.org/guide)",
    ].join("\n"), notesTruncated: query === "downloading",
  }
  const updated = state === "complete" || state === "current"
  const status: UpdateStatus = {
    installedVersion: updated ? release.version : "0.1.1", repository: "Rismondo-NET/STYRIMP", connected: state !== "unconfigured", state,
    step: query === "offline" ? "stop" : state === "installing" ? "build" : state === "recovery" ? "restore" : null,
    progress: query === "downloading" ? { done: 10485760, total: 16777216 } : null,
    cause: state === "failed" ? query === "rollback" ? "trial" : query === "backup" ? "backup" : "build" : null,
    tokenStored: state === "unconfigured" ? undefined : false,
    automaticChecks: true, nextCheck: ["installing", "recovery", "prepared"].includes(state) ? null : "2026-12-21T03:00:00Z",
    lastCheck: state === "unconfigured" ? null : at, message,
    release: state === "unconfigured" || updated ? null : release,
    installedRelease: updated ? release : null,
    lastResult: state === "unconfigured" ? null : {
      action: state === "failed" || state === "complete" ? "install" : ["prepared", "installing", "recovery"].includes(state) ? "prepare" : "check",
      id: "fixture", version: ["current", "available", "preparing"].includes(state) ? null : "0.2.0",
      state: state === "recovery" || state === "installing" ? "prepared" : state,
      message: state === "failed" ? message : null, rolledBack: query === "rollback", at,
    },
  }
  return <PortalShell {...previewScope(customerId)} preview previewClientSecrets={buildClientSecretsFixture()} variant="admin" active="settings"
    me={{ displayName: "Partner administrator", roles: ["Partner.Admin"] }}>
    <PlatformUpdates initial={status} preview disconnected={query === "offline"} loadedVersion={query === "complete" ? "0.1.1" : status.installedVersion!} />
  </PortalShell>
}
