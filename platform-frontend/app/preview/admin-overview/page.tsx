import { notFound } from "next/navigation"
import PartnerOverview from "@/components/PartnerOverview"
import ConsolePreview from "@/components/preview/ConsolePreview"
import { switcherPreviewCustomers } from "@/components/preview/fixtures"
import { buildPreviewMe } from "@/components/licenses/preview-fixtures"

export const dynamic = "force-dynamic"

export default async function Preview({ searchParams }: { searchParams: Promise<{ state?: string; customerId?: string; role?: string }> }) {
  if (process.env.NODE_ENV === "production" || process.env.STYRIMP_PREVIEW_FIXTURES !== "1") notFound()
  const { customerId, state, role } = await searchParams
  if ((customerId && customerId !== "all") || role === "operator" || ["stale", "unsynced", "error"].includes(state ?? ""))
    return <ConsolePreview page="admin-overview" mixedBasket={false} />
  const readAt = "2026-04-20T18:00:00Z"
  const first = state === "setup" || state === "empty"
  // setup-<stage>: one customer was just added. Each stage is a different mix of what the server could read.
  const stage = state?.startsWith("setup-") ? state.slice(6) : ""
  const calm = state === "calm" || Boolean(stage)
  const synced = stage === "late" || stage === "approve"
  const customers = first ? [] : switcherPreviewCustomers.slice(0, stage ? 1 : 3).map((customer, i) => ({
    ...customer, status: stage === "suspended" ? "suspended" : "active", autopilotPartnerCenterLastSyncedAt: stage && !synced ? undefined : readAt,
    autopilotPartnerCenterLastFailedAt: !calm && !i ? "2026-04-20T18:10:00Z" : undefined,
    autopilotPartnerCenterDeviceCount: [15, 23, 26][i],
  }))
  const sync = (value: string, waitUntil: string | null = null) => ({ state: value, customerId: switcherPreviewCustomers[0].id, startedAt: "2026-04-20T18:00:00Z", waitUntil })
  const details: Record<string, object> = {
    queued: { jobsEnabled: true, modulesChosen: false, pendingRequests: 0, backupEnabled: true, sync: sync("queued") },
    "pc-wait": { jobsEnabled: true, modulesChosen: false, pendingRequests: 0, backupEnabled: true, sync: sync("waiting", "2026-04-20T18:45:00Z") },
    failed: { jobsEnabled: true, modulesChosen: false, pendingRequests: 0, backupEnabled: true, sync: sync("failed") },
    "jobs-off": { jobsEnabled: false, modulesChosen: false, pendingRequests: 0, backupEnabled: false, sync: { state: "none", customerId: null, startedAt: null, waitUntil: null } },
    late: { jobsEnabled: true, modulesChosen: true, pendingRequests: 0, backupEnabled: true, sync: sync("done") },
    approve: { jobsEnabled: true, modulesChosen: true, pendingRequests: 2, backupEnabled: true, sync: sync("done") },
    suspended: { jobsEnabled: true, modulesChosen: false, pendingRequests: 0, activeCustomers: 0, backupEnabled: true, sync: sync("done") },
  }
  const setup = { connected: state !== "empty", customer: !first, synced: stage ? synced : !first, prices: false,
    backup: state === "partial" ? null : stage ? false : !first, configured: state !== "empty", signIn: synced, approved: false,
    ...(stage && { first: details[stage] ?? details.queued }) }
  const data = { staffCheckRequired: state === "staff", readAt: "2026-04-20T18:15:00Z", customers: customers.map(({ id, name, status }, i) => ({
    id, name, status, oldestPendingAt: !calm && i === 1 ? readAt : null,
    devices: { syncedAt: readAt, unidentified: 0 },
    licenses: { licensesSyncEnabled: true, licensesLastSyncSuccessAt: readAt, hasSubscriptions: true,
      waiting: !calm && i === 2 ? 2 : 0, toOrder: 0, suspended: 0, renewingKeys: !calm && !i ? ["example:2026-05-01"] : [],
      // Windows that close within 48 hours: two customers with a recent sync, one with a recorded deadline to confirm.
      ...(state === "windows" && { returnWindows: [
        { syncNeeded: false, count: 2, syncedAt: readAt, closing: [{ id: "pc-window-standard", until: "2026-04-20T23:00:00Z", name: "Microsoft 365 Business Standard" }, { id: "pc-window-exchange", until: "2026-04-21T12:00:00Z", name: "Exchange Online (Plan 1)" }] },
        { syncNeeded: false, count: 1, syncedAt: readAt, closing: [{ id: "pc-window-teams", until: "2026-04-21T08:30:00Z", name: "Teams Premium" }] },
        { syncNeeded: false, count: 1, syncedAt: "2026-04-17T10:00:00Z", closing: [{ id: "pc-window-project", until: "2026-04-21T11:00:00Z", name: "Project Plan 3" }] }][i] }),
      // One window that closes a few seconds after the page was read, to see an alert end by itself.
      ...(state === "windows-closing" && i === 0 && { returnWindows: { syncNeeded: false, count: 1, syncedAt: readAt, closing: [{ id: "pc-window-standard", until: "2026-04-20T18:15:04Z", name: "Microsoft 365 Business Standard" }] } }),
      ...(state === "windows" && i === 2 && { licensesLastSyncSuccessAt: "2026-04-17T10:00:00Z" }),
      ...(state === "renewals" && i < 2 && { renewals: i ? { dueSoon: 2, due: 0, needsReview: 0, newestAt: readAt, nextDate: "2026-05-08" }
        : { dueSoon: 1, due: 1, needsReview: 1, newestAt: readAt, nextDate: "2026-05-01" } }) },
  })) }
  return <PartnerOverview preview accessPaused={state === "paused" || (state === "unavailable" ? null : false)} me={buildPreviewMe("admin", "approval_required")} customers={customers}
    setup={state === "unavailable" ? null : setup} data={state === "partial" || state === "unavailable" ? null : data} />
}
