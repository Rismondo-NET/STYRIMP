import { formatDate, viennaDayNumber } from "./datetime.ts"
import type { LicenseCommerceActionSummary, LicenseSubscriptionSummaryItem, RenewalState } from "../types/customers"

type Request = Pick<LicenseCommerceActionSummary, "status" | "renewal" | "updatedAt">
type Subscription = Pick<LicenseSubscriptionSummaryItem, "quantity" | "renewalRequest">

/** A renewal date is a calendar day, so it reads the same in every time zone. */
export const renewalDay = (date?: string | null) => date && /^\d{4}-\d{2}-\d{2}$/.test(date) ? formatDate(`${date}T12:00:00Z`) : "—"

export function verificationLabel(row: LicenseCommerceActionSummary, admin: boolean) {
  if (row.status !== "executed") return null
  if (!admin) return row.confirmedByMicrosoft ? "Confirmed by Microsoft" : null
  switch (row.verification?.state) {
    case "confirmed": return "Confirmed by Partner Center"
    case "pending": return row.verification.matchesAtLastCheck && row.verification.readAt ? "Matches at last check" : "Not visible yet"
    case "differs": return "Differs"
    case "uncheckable": return "Cannot be checked"
    default: return null
  }
}

export const renewalStateLabels: Record<RenewalState, string> = {
  waiting: "Waiting for approval", approved: "Approved", due_soon: "Due soon", due: "Due", needs_review: "Check needed",
  unconfirmed: "Cannot be confirmed", completed: "Completed", closed: "Closed",
}

/** Status colours follow the Orders table: amber asks for a person, red needs a decision, green is done. */
export function renewalTone(state: RenewalState) {
  return state === "completed" ? "success" : state === "needs_review" ? "danger" : state === "approved" ? "info"
    : state === "waiting" || state === "due_soon" || state === "due" ? "warning" : "neutral"
}

export const isRenewalStatus = (status: string) => status.trim().toLowerCase().startsWith("renewal_")

/** One sentence for the person, in the words of the audience. The stored status says whether it is approved, whatever the date says. */
export function renewalNextStep({ state, status, admin, canComplete = true, confirmCancellation }: { state: RenewalState; status: string; admin: boolean; canComplete?: boolean; confirmCancellation?: boolean }) {
  const waiting = status.trim().toLowerCase() !== "renewal_approved"
  if (state === "completed") return admin ? "Marked as scheduled by staff. Check the result in Partner Center." : "Your partner marked this change as scheduled. Contact them if the subscription does not change on the renewal date."
  if (state === "closed") return "No further action is needed."
  if (admin) {
    if (state === "needs_review") return `Check the subscription in Partner Center, then ${waiting ? "reject or withdraw the request" : "choose Could not complete or withdraw the request"}.${canComplete ? " If you scheduled it anyway, mark it as scheduled with a note." : ""}`
    if (state === "unconfirmed") return "Sync licenses to confirm the details."
    if (!waiting && confirmCancellation) return "Auto-renew is off. Confirm in Partner Center that the end of term is set to Cancel, then choose Mark as scheduled and add a note."
    return waiting ? "Approve or reject this request. Nothing changes at Microsoft before a person schedules it."
      : "Schedule this in Partner Center, then mark it as scheduled."
  }
  if (state === "needs_review") return "Your partner is checking this request because the subscription has changed. Nothing changes at Microsoft meanwhile."
  if (state === "unconfirmed") return "Your partner confirms the subscription before scheduling the change."
  return waiting ? "Your partner will review the request. Nothing changes at Microsoft before your partner schedules it."
    : "Your partner schedules the change in Partner Center. Nothing changes at Microsoft before that."
}

/** What the person is told while choosing the renewal. */
export const renewalPromise = (admin: boolean) => admin
  ? "A partner administrator schedules it in Partner Center. Nothing changes at Microsoft before that."
  : "Your partner schedules it in Partner Center. Nothing changes at Microsoft before that."

/** Fewer seats go to the renewal by default. More seats and a request without a number never do. */
export function renewalChoice(action: string, quantity: string, item: Subscription | undefined, timing?: "now" | "renewal") {
  const option = item?.renewalRequest
  const possible = Boolean(option?.date) && (option?.possible === true || (action === "cancel" && option?.cancellationPossible === true))
  const seats = Number(quantity)
  const fewer = action === "change_quantity" && item?.quantity != null && Number.isInteger(seats) && seats >= 1 && seats < item.quantity
  const offered = possible && (fewer || action === "cancel")
  return {
    offered, date: offered ? item!.renewalRequest!.date! : null,
    reason: !possible && (fewer || action === "cancel") ? item?.renewalRequest?.reason ?? null : null,
    atRenewal: offered && (timing ? timing === "renewal" : action === "change_quantity"),
  }
}

const dayNumber = (date: string) => Date.parse(`${date}T00:00:00Z`) / 86_400_000

/**
 * Open renewal requests staff have to look at, counted like the API does. The state of a request whose details cannot be
 * confirmed follows its date: today is due, one to seven days ahead is due soon, a date that has passed needs a check.
 */
export function renewalFacts(requests: readonly Request[], now = Date.now()) {
  const counts = { dueSoon: 0, due: 0, needsReview: 0, newestAt: null as string | null, nextDate: null as string | null }
  const today = viennaDayNumber(now)
  for (const { renewal, updatedAt } of requests) {
    if (!renewal) continue
    let state: RenewalState | null = renewal.state
    if (state === "unconfirmed") {
      const days = dayNumber(renewal.date) - today
      state = Number.isNaN(days) ? null : days < 0 ? "needs_review" : days === 0 ? "due" : days <= 7 ? "due_soon" : null
    }
    if (state !== "due_soon" && state !== "due" && state !== "needs_review") continue
    if (state === "due_soon") {
      counts.dueSoon++
      if (!counts.nextDate || renewal.date < counts.nextDate) counts.nextDate = renewal.date
    } else counts[state === "due" ? "due" : "needsReview"]++
    if (!counts.newestAt || Date.parse(updatedAt) > Date.parse(counts.newestAt)) counts.newestAt = updatedAt
  }
  return counts
}

/** What the person saw when they last touched a draft. The draft is only sent as that. */
export type DraftSeen = { seats: number | null; timing: "now" | "renewal"; date: string | null }
type Draft = { actionType: string; requestedQuantity: string; timing?: "now" | "renewal"; seen?: DraftSeen }

export function draftSeen(draft: Draft, item: Subscription | undefined): DraftSeen {
  const choice = renewalChoice(draft.actionType, draft.requestedQuantity, item, draft.timing)
  return { seats: item?.quantity ?? null, timing: choice.atRenewal ? "renewal" : "now", date: choice.atRenewal ? choice.date : null }
}

/** Plain sentences for what a refresh changed since the person saw the draft. Empty when nothing did. */
export function draftChanges(draft: Draft, item: Subscription | undefined) {
  const { seen } = draft
  if (!seen || !item || !["change_quantity", "cancel"].includes(draft.actionType)) return []
  const now = draftSeen(draft, item)
  const reasons: string[] = []
  if (draft.actionType === "change_quantity" && now.seats !== seen.seats)
    reasons.push(now.seats == null ? "The seat count is no longer known." : seen.seats == null ? `The subscription now has ${now.seats} seats.` : `The subscription now has ${now.seats} seats, it had ${seen.seats}.`)
  const choice = renewalChoice(draft.actionType, draft.requestedQuantity, item, draft.timing)
  if (seen.timing === "renewal") {
    if (!choice.offered) reasons.push(item.renewalRequest?.possible === true ? "The request would no longer reduce the seats at renewal." : "A request at renewal is no longer possible.")
    else if (!choice.atRenewal) reasons.push("The request would now happen immediately, not at renewal.")
    else if (now.date !== seen.date) reasons.push(`The renewal date changed from ${renewalDay(seen.date)} to ${renewalDay(now.date)}.`)
  } else if (now.timing === "renewal") reasons.push(`The request would now happen at renewal on ${renewalDay(now.date)}, not now.`)
  return reasons
}

/**
 * What the person has seen after their own edit. A change from a refresh stays open until they confirm it, and while the
 * subscription is still loading the earlier state is kept, so the edit cannot turn a renewal into an immediate request.
 */
export function seenAfterEdit(before: Draft, next: Draft, item: Subscription | undefined) {
  return !item || draftChanges(before, item).length ? next.seen : draftSeen(next, item)
}

/** The seat change against the inventory as it is now. */
export function seatChange(action: string, quantity: string, item: Subscription | undefined) {
  const seats = Number(quantity), current = item?.quantity
  if (action !== "change_quantity" || current == null || !Number.isInteger(seats) || seats < 1 || seats === current) return null
  const count = Math.abs(seats - current), noun = count === 1 ? "seat" : "seats"
  return seats > current ? `Adds ${count} ${noun} to the current ${current}. This is requested for now, not for the renewal.` : `Removes ${count} of the current ${current} seats.`
}
