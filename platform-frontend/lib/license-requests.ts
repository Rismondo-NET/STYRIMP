import type { LicenseBasketDraft } from "../components/licenses/LicenseWorkbench"
import type { LicenseCommerceActionSummary } from "../types/customers"
import { readSeatFields } from "./assigned-seats.ts"

export type RequestNotice = { tone: "success" | "info" | "error"; message: string }
export type SubmittedRequests = { created: LicenseCommerceActionSummary[]; submittedDraftIds: string[]; notice: RequestNotice }

function isRecordOf(draft: LicenseBasketDraft, payload: unknown): payload is LicenseCommerceActionSummary {
  const record = payload as Partial<LicenseCommerceActionSummary> | null
  return typeof record?.id === "string" && record.id.trim() !== "" && record.actionType === draft.actionType && typeof record.status === "string"
}

/** A cancellation has no number of seats, however the cart got there. */
export function requestBody(draft: LicenseBasketDraft) {
  const cancel = draft.actionType === "cancel"
  // The browser's own clock is not used to judge the time here. The dialog and the server do that.
  const reading = draft.actionType === "change_quantity" ? readSeatFields(draft, Infinity).reading : null
  return {
    actionType: draft.actionType,
    partnerCenterSubscriptionId: draft.partnerCenterSubscriptionId || null,
    ...(!cancel && { requestedQuantity: draft.requestedQuantity ? Number(draft.requestedQuantity) : null,
      requestedSeatDelta: draft.requestedSeatDelta ? Number(draft.requestedSeatDelta) : null }),
    targetOfferId: draft.targetOfferId || null,
    targetSkuId: draft.targetSkuId || null,
    productTitle: draft.productTitle,
    termDuration: draft.termDuration,
    billingPlan: draft.billingPlan,
    targetAzureSubscriptionName: draft.targetAzureSubscriptionName || null,
    confirmationNote: draft.confirmationNote || null,
    ...(reading && { assignedSeats: reading.assignedSeats, assignedSeatsReadAt: reading.readAt }),
    ...(draft.atRenewal && draft.renewalDate && { atRenewal: true, renewalDate: draft.renewalDate }),
  }
}

/** Sends each draft on its own. A draft without a confirmed answer stays in the cart, and the notice says why. */
export async function submitLicenseRequests(url: string, drafts: readonly LicenseBasketDraft[], send: typeof fetch = fetch): Promise<SubmittedRequests> {
  const created: LicenseCommerceActionSummary[] = []
  const submittedDraftIds: string[] = []
  const refused: string[] = []
  const unconfirmed: string[] = []

  for (const draft of drafts) {
    try {
      const response = await send(url, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(requestBody(draft)),
      })
      const payload = await response.json().catch(() => null) as LicenseCommerceActionSummary | { message?: string } | null
      if (response.ok && isRecordOf(draft, payload)) {
        submittedDraftIds.push(draft.id)
        created.unshift(payload)
      } else if (response.status >= 400 && response.status < 500) {
        refused.push(`${draft.title}: ${(payload as { message?: string } | null)?.message || "Try again."}`)
      } else {
        // A server error or an unreadable answer does not say whether the request was recorded.
        unconfirmed.push(draft.title)
      }
    } catch {
      // The request may have arrived before the connection broke.
      unconfirmed.push(draft.title)
    }
  }

  const count = submittedDraftIds.length
  const submitted = `${count} request${count === 1 ? "" : "s"} submitted.`
  const problems = [
    ...(refused.length ? [`Not submitted: ${refused.join(" ")}`] : []),
    ...(unconfirmed.length ? [`No confirmation for ${unconfirmed.join(", ")}. Check Orders before you submit again.`] : []),
  ]
  return {
    created, submittedDraftIds,
    notice: problems.length
      ? { tone: "error", message: [...(count ? [submitted] : []), ...problems].join(" ") }
      : { tone: "success", message: submitted },
  }
}
