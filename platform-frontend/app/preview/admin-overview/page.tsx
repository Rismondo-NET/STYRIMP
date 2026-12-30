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
  const calm = state === "calm"
  const customers = first ? [] : switcherPreviewCustomers.slice(0, 3).map((customer, i) => ({
    ...customer, status: "active", autopilotPartnerCenterLastSyncedAt: readAt,
    autopilotPartnerCenterLastFailedAt: !calm && !i ? "2026-04-20T18:10:00Z" : undefined,
    autopilotPartnerCenterDeviceCount: [15, 23, 26][i],
  }))
  const setup = { connected: state !== "empty", customer: !first, synced: !first, prices: false,
    backup: state === "partial" ? null : !first, configured: state !== "empty", signIn: false, approved: false }
  const data = { staffCheckRequired: state === "staff", readAt: "2026-04-20T18:15:00Z", customers: customers.map(({ id, name, status }, i) => ({
    id, name, status, oldestPendingAt: !calm && i === 1 ? readAt : null,
    devices: { syncedAt: readAt, unidentified: 0 },
    licenses: { licensesSyncEnabled: true, licensesLastSyncSuccessAt: readAt, hasSubscriptions: true,
      waiting: !calm && i === 2 ? 2 : 0, toOrder: 0, suspended: 0, renewingKeys: !calm && !i ? ["example:2026-05-01"] : [],
      ...(state === "renewals" && i < 2 && { renewals: i ? { dueSoon: 2, due: 0, needsReview: 0, newestAt: readAt, nextDate: "2026-05-08" }
        : { dueSoon: 1, due: 1, needsReview: 1, newestAt: readAt, nextDate: "2026-05-01" } }) },
  })) }
  return <PartnerOverview preview accessPaused={state === "paused" || (state === "unavailable" ? null : false)} me={buildPreviewMe("admin", "approval_required")} customers={customers}
    setup={state === "unavailable" ? null : setup} data={state === "partial" || state === "unavailable" ? null : data} />
}
