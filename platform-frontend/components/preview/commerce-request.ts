import { awaitsApproval } from "@/lib/dashboard-data"
import type { RequestSender } from "@/components/licenses/RequestsTable"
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

export function previewRights(row: Row, admin: boolean, viewer: boolean) {
  const waiting = awaitsApproval(row)
  const partner = !admin && row.createdByDisplayName === "Robin Admin"
  return { ...row, offerChecked: admin ? row.offerChecked : null, createdByDisplayName: partner ? "Your partner" : row.createdByDisplayName,
    createdByEmail: partner ? null : row.createdByEmail,
    decidedByDisplayName: !admin && row.decidedByDisplayName === "Robin Admin" ? "Your partner" : row.decidedByDisplayName,
    canDecide: admin && waiting, canCancel: (!viewer && waiting) || (admin && row.status === "approved"),
    canComplete: admin && row.status === "approved", canDelete: admin && (waiting || ["cancelled", "rejected"].includes(row.status)) }
}

/** Synthetic data stays inside this preview, including new Azure rows. */
export function commercePreview(rows: Row[], customerId: string, admin: boolean, mode: string): RequestSender {
  const records = new Map(rows.map(row => [row.id, row]))
  return async (path, init) => {
    const data = init?.body ? JSON.parse(String(init.body)) : {}
    const now = new Date().toISOString()
    const user = admin ? "Robin Admin" : "Ava Richter"
    const [id, command] = path.split("/actions/")[1]?.split("/") ?? []
    if (init?.method === "DELETE") {
      records.delete(id)
      return Response.json({ id })
    }
    const row = records.get(id)
    const target = azureInventory.plans?.flatMap(plan => plan.subscriptions).find(item => item.id === data.partnerCenterSubscriptionId)
    const states: Record<string, string> = { approve: "approved", reject: "rejected", cancel: "cancelled", complete: "executed" }
    const approved = mode === "self_service"
    const updated = previewRights(row ? {
      ...row, status: states[command === "cancel" ? command : data.decision], updatedAt: now, decidedAt: now,
      decisionNote: data.note, decidedByDisplayName: user, executedAt: data.decision === "complete" ? now : null,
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
