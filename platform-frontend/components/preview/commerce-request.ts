import { awaitsApproval, isApprovedRequest } from "@/lib/dashboard-data"
import { escapeExportCsvCell } from "@/lib/csv-export"
import type { RequestSender, RequestItem } from "@/components/licenses/RequestsTable"
import type { Inventory } from "@/components/azure/AzureWorkspace"
import type { LicenseCommerceActionSummary as Row } from "@/types/customers"

export const azureInventory: Inventory = {
  inventoryReadAt: "2026-04-20T08:30:00Z", inventoryStale: false,
  plans: [{
    id: "00000000-0000-4000-8000-000000000001", friendlyName: "Azure plan", status: "active", readAt: "2026-04-20T16:05:00Z",
    subscriptions: [
      { id: "00000000-0000-4000-8000-000000000002", friendlyName: "Production", status: "active" },
      { id: "00000000-0000-4000-8000-000000000003", friendlyName: "Training lab", status: "suspended" },
    ],
  }, {
    id: "00000000-0000-4000-8000-000000000004", friendlyName: "Research", status: "active", readAt: "2026-04-20T16:10:00Z",
    subscriptions: [{ id: "00000000-0000-4000-8000-000000000005", friendlyName: "Sandbox", status: "active" }],
  }],
}

/** The API adds this to seat reductions for partner administrators only. */
function previewSeats(row: Row, admin: boolean): Row["seatEvidence"] {
  const delta = row.requestedSeatDelta ?? 0
  if (!admin || row.actionType !== "change_quantity" || !(row.renewal || delta < 0)) return undefined
  const requestedTotal = row.requestedQuantity ?? null
  const assigned = row.seatEvidence?.assigned ?? null
  return { assigned, requestedTotal, purchasedSeats: row.renewal?.seats ?? (requestedTotal == null ? null : requestedTotal - delta),
    belowAssigned: assigned != null && requestedTotal != null && requestedTotal < assigned.seats,
    canEdit: awaitsApproval(row) || isApprovedRequest(row) }
}

export function previewRights(row: Row, admin: boolean, viewer: boolean) {
  const waiting = awaitsApproval(row)
  // Rejecting is allowed for every waiting request and for a renewal in review. Completing is not allowed while the details cannot be confirmed.
  const review = (isApprovedRequest(row) || waiting) && row.renewal?.state === "needs_review"
  const license = !row.azureSubscription && !row.actionType.startsWith("azure_")
  const partner = !admin && row.createdByDisplayName === "Robin Admin"
  return { ...row, seatEvidence: previewSeats(row, admin), alreadyVisible: admin && isApprovedRequest(row) ? row.alreadyVisible : undefined, offerChecked: admin ? row.offerChecked : null, createdByDisplayName: partner ? "Your partner" : row.createdByDisplayName,
    createdByEmail: partner ? null : row.createdByEmail,
    decidedByDisplayName: !admin && row.decidedByDisplayName === "Robin Admin" ? "Your partner" : row.decidedByDisplayName,
    canReopen: admin && license && row.status === "executed" && row.verification?.state !== "confirmed" &&
      Boolean(row.executedAt && Date.parse(row.executedAt) >= Date.now() - 30 * 86400000),
    canReportIncomplete: admin && license && isApprovedRequest(row),
    canDecide: admin && (waiting || review), canCancel: (!viewer && waiting) || (admin && isApprovedRequest(row)),
    canComplete: admin && ((isApprovedRequest(row) && row.renewal?.state !== "unconfirmed") || review), canDelete: admin && (waiting || ["cancelled", "rejected"].includes(row.status)) }
}

/** Synthetic data stays inside this preview, including new Azure rows. */
export function commercePreview(rows: RequestItem[], customerId: string, admin: boolean, mode: string, state?: string | null): RequestSender {
  let failNext = state === "partial" || state === "expired"
  const records = new Map(rows.map(row => [row.id, row]))
  return async (path, init) => {
    if (path.endsWith("/estimate")) {
      const row = records.get(path.split("/").at(-2)!)
      if (!admin || !row || state === "estimate-error") return new Response(null, { status: 503 })
      const buy = row.actionType === "buy"
      const seats = buy ? row.requestedQuantity : row.requestedSeatDelta
      const priced = seats && seats > 0 && state !== "no-prices"
      return Response.json({ currency: "EUR", listMonth: "2026-04-01", seats: seats == null ? null : Math.max(0, seats),
        billingCycle: buy ? "MONTHLY" : "ANNUAL", total: priced ? seats * (buy ? 10 : 120) : null,
        partnerCost: priced ? seats * (buy ? 8 : 96) : null })
    }
    if (path.startsWith("/api/v1/admin/requests/") || path.includes("/actions/page?") || path.includes("/actions/export?")) {
      performance.mark(path)
      const query = new URLSearchParams(path.split("?")[1])
      if (state === "error" || failNext && query.has("cursor")) {
        failNext = false
        return new Response(null, { status: state === "expired" ? 400 : 503 })
      }
      return previewPage(Array.from(records.values()), query)
    }
    const data = init?.body ? JSON.parse(String(init.body)) : {}
    const now = new Date().toISOString()
    const user = admin ? "Robin Admin" : "Ava Richter"
    const [id, command] = path.split("/actions/")[1]?.split("/") ?? []
    // Every decision is refused, or somebody else changed the request first.
    if (state === "decision-denied") return Response.json({ message: "You can no longer change this request." }, { status: 403 })
    if (state === "decision-conflict") return Response.json({ message: "The request changed." }, { status: 409 })
    if (init?.method === "DELETE") {
      records.delete(id)
      return Response.json({ id })
    }
    const row = records.get(id)
    if (command === "assigned-seats" && row?.seatEvidence) {
      const assigned = data.assignedSeats == null ? null : { seats: data.assignedSeats, readAt: data.readAt, enteredAt: now, enteredBy: user,
        olderThanSevenDays: Date.now() - Date.parse(data.readAt) > 7 * 86_400_000 }
      const changed = previewRights({ ...row, seatEvidence: { ...row.seatEvidence, assigned } }, admin, false)
      records.set(id, changed)
      return Response.json(changed)
    }
    const target = azureInventory.plans?.flatMap(plan => plan.subscriptions).find(item => item.id === data.partnerCenterSubscriptionId)
    if (data.hintReadAt) performance.mark("completion " + data.hintReadAt)
    const decision = command === "cancel" ? command : data.decision
    const states: Record<string, string> = { reopen: row?.renewal ? "renewal_approved" : "approved", approve: row?.renewal ? "renewal_approved" : "approved", reject: "rejected", cancel: "cancelled", complete: "executed" }
    const approved = mode === "self_service"
    if (row?.renewal && ["needs_review", "unconfirmed"].includes(row.renewal.state) && decision === "approve")
      return Response.json({ message: row.renewal.state === "unconfirmed" ? "Sync licenses to confirm the details first." : "This request needs a check first. Reject it, or check the subscription and mark it as scheduled with a note." }, { status: 400 })
    if (row?.renewal?.state === "needs_review" && decision === "complete" && !data.note?.trim())
      return Response.json({ message: "Add a note on what you checked." }, { status: 400 })
    const renewalStates: Record<string, "approved" | "completed" | "closed"> = { reopen: "approved", approve: "approved", reject: "closed", cancel: "closed", complete: "completed" }
    const updated = previewRights(row ? {
      ...row, status: states[decision], updatedAt: now, decidedAt: now,
      reopened: decision === "reopen", couldNotComplete: decision === "reject" && isApprovedRequest(row),
      expectedTotal: decision === "reopen" && row.requestedSeatDelta ? row.verification?.expectedTotal : undefined,
      verification: undefined, confirmedByMicrosoft: undefined, alreadyVisible: undefined,
      decisionNote: data.note, decidedByDisplayName: user, executedAt: decision === "complete" ? now : null,
      renewal: row.renewal && { ...row.renewal, state: renewalStates[decision] },
    } : {
      ...data, id: crypto.randomUUID(), customerId, createdAt: now, updatedAt: now, createdByDisplayName: user,
      targetAzureSubscriptionName: target?.friendlyName ?? data.targetAzureSubscriptionName, azureSubscription: Boolean(target),
      status: approved ? "approved" : "pending_approval", providerWriteAttempted: false,
      decidedAt: approved ? now : null, decidedByDisplayName: approved ? "Customer self-service setting" : null,
    }, admin, false)
    records.set(updated.id, updated)
    return Response.json(updated)
  }
}

function previewPage(rows: RequestItem[], query: URLSearchParams) {
  const search = query.get("search")?.trim().toLowerCase()
  const category = query.get("status") ?? "open"
  const sort = query.get("sort") ?? "updated"
  const sign = query.get("direction") === "desc" ? -1 : 1
  const cells = (row: RequestItem): Record<string, string | number> => ({
    request: row.targetAzureSubscriptionName || row.productTitle || row.targetSkuId || "Subscription",
    creator: row.createdByDisplayName || "Not recorded", customer: row.customerName ?? "",
    quantity: row.requestedQuantity ?? row.requestedSeatDelta ?? 0, created: row.createdAt, updated: row.updatedAt,
    status: awaitsApproval(row) ? "pending_approval" : isApprovedRequest(row) ? "approved" : row.status,
    actions: row.canReopen ? "Reopen request" : row.canReportIncomplete ? "Could not complete" : row.alreadyVisible && row.canComplete ? "Mark completed" : row.canDecide ? "Approve or reject" : row.canComplete ? row.renewal ? "Schedule" : "Order" : row.canCancel ? "Withdraw" : "",
    renewalDate: row.renewal?.date ?? "",
  })
  const filtered = rows.filter(row => (!query.get("type") || row.actionType === query.get("type")) &&
    (!search || [...Object.values(cells(row)), row.confirmationNote, row.decisionNote].join(" ").toLowerCase().includes(search)))
  const matches = (row: RequestItem, key: string) => key === "all" || (key === "open"
    ? awaitsApproval(row) || isApprovedRequest(row) : cells(row).status === key)
  const counts = Object.fromEntries(["open", "all", "pending_approval", "approved", "executed", "rejected", "cancelled", "failed"]
    .map(key => [key, filtered.filter(row => matches(row, key)).length]))
  const ordered = filtered.filter(row => matches(row, category)).sort((a, b) => {
    const left = cells(a)[sort], right = cells(b)[sort]
    return left === right ? a.id.localeCompare(b.id) : (left < right ? -sign : sign)
  })
  if (query.has("columns")) {
    const keys = query.get("columns")!.split(",")
    const lines = ordered.map(row => keys.map(key => escapeExportCsvCell(String(cells(row)[key]))).join(","))
    return new Response([keys.join(","), ...lines].join("\n"), { headers: { "Content-Type": "text/csv" } })
  }
  const start = ordered.findIndex(row => row.id === query.get("cursor")) + 1
  const items = ordered.slice(start, start + 50)
  return Response.json({ items, counts, total: ordered.length,
    standing: { waiting: rows.filter(awaitsApproval).length, approved: rows.filter(isApprovedRequest).length },
    types: Array.from(new Set(rows.map(row => row.actionType))),
    hasActions: ordered.some(row => row.canReopen || row.canReportIncomplete || row.canDecide || row.canComplete || row.canCancel),
    linked: rows.find(row => row.id === query.get("requestId")) ?? null,
    nextCursor: start + 50 < ordered.length ? items.at(-1)?.id : null })
}
