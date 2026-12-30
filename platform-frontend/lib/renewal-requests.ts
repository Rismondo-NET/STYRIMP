import { formatDate } from "./datetime.ts"
import type { LicenseCommerceActionSummary, LicenseSubscriptionSummaryItem, RenewalState } from "../types/customers"

type Request = Pick<LicenseCommerceActionSummary, "status" | "renewal" | "updatedAt">
type Subscription = Pick<LicenseSubscriptionSummaryItem, "quantity" | "renewalRequest">

/** A renewal date is a calendar day, so it reads the same in every time zone. */
export const renewalDay = (date?: string | null) => date && /^\d{4}-\d{2}-\d{2}$/.test(date) ? formatDate(`${date}T12:00:00Z`) : "—"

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

/** One sentence for the person, in the words of the audience. Nothing changes at Microsoft until a person schedules it. */
export function renewalNextStep(state: RenewalState, admin: boolean, canComplete = true) {
  if (admin) switch (state) {
    case "waiting": return "Approve or reject this request. Nothing changes at Microsoft before a person schedules it."
    case "approved": case "due_soon": case "due": return "Schedule this in Partner Center, then mark it as scheduled."
    case "needs_review": return `Check the subscription in Partner Center, then reject or withdraw the request.${canComplete ? " If you scheduled it anyway, mark it as scheduled with a note." : ""}`
    case "unconfirmed": return "The last license sync is missing or old, so the subscription cannot be confirmed. Check it in Partner Center before you schedule this."
    case "completed": return "Scheduled in Partner Center. Nothing else is needed."
    default: return "No further action is needed."
  }
  switch (state) {
    case "waiting": return "Your partner will review the request. Nothing changes at Microsoft before your partner schedules it."
    case "approved": case "due_soon": case "due": return "Your partner schedules the change in Partner Center. Nothing changes at Microsoft before that."
    case "needs_review": return "Your partner is checking this request because the subscription has changed. Nothing changes at Microsoft meanwhile."
    case "unconfirmed": return "Your partner confirms the subscription before scheduling the change."
    case "completed": return "Your partner has scheduled this change. Contact them if the subscription does not change on the renewal date."
    default: return "No further action is needed."
  }
}

/** What the person is told while choosing the renewal. */
export const renewalPromise = (admin: boolean) => admin
  ? "A partner administrator schedules it in Partner Center. Nothing changes at Microsoft before that."
  : "Your partner schedules it in Partner Center. Nothing changes at Microsoft before that."

/** Fewer seats go to the renewal by default. More seats and a request without a number never do. */
export function renewalChoice(action: string, quantity: string, item: Subscription | undefined, timing?: "now" | "renewal") {
  const possible = item?.renewalRequest?.possible === true && Boolean(item.renewalRequest.date)
  const seats = Number(quantity)
  const fewer = action === "change_quantity" && item?.quantity != null && Number.isInteger(seats) && seats >= 1 && seats < item.quantity
  const offered = possible && (fewer || action === "cancel")
  return {
    offered, date: offered ? item!.renewalRequest!.date! : null,
    reason: !possible && (fewer || action === "cancel") ? item?.renewalRequest?.reason ?? null : null,
    atRenewal: offered && (timing ? timing === "renewal" : action === "change_quantity"),
  }
}

/** Open renewal requests staff have to look at. Reminders and the bell count the same states. */
export function renewalFacts(requests: readonly Request[]) {
  const counts = { dueSoon: 0, due: 0, needsReview: 0, newestAt: null as string | null, nextDate: null as string | null }
  for (const { renewal, updatedAt } of requests) {
    if (!renewal || !["due_soon", "due", "needs_review"].includes(renewal.state)) continue
    if (renewal.state === "due_soon") {
      counts.dueSoon++
      if (!counts.nextDate || renewal.date < counts.nextDate) counts.nextDate = renewal.date
    } else counts[renewal.state === "due" ? "due" : "needsReview"]++
    if (!counts.newestAt || Date.parse(updatedAt) > Date.parse(counts.newestAt)) counts.newestAt = updatedAt
  }
  return counts
}
