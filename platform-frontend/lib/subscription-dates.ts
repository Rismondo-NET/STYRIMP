import type { LicenseSubscriptionSummaryItem as Subscription } from "../types/customers"
import { formatDate, formatDateTime, viennaDayNumber } from "./datetime.ts"

export const renewalFilters = {
  "30": "Due within 30 days",
  "60": "Due within 60 days",
  "90": "Due within 90 days",
  ending: "Ending within 30 days",
  renewing: "Long terms renewing, 30 days",
}

export type RenewalFilter = keyof typeof renewalFilters

/** Partner console only. Lists active subscriptions whose stored cancellation deadline lies ahead. */
export const returnWindowFilter = { window: "Return window open" }
export type ViewFilter = RenewalFilter | keyof typeof returnWindowFilter

/**
 * A complete successful sync within the last 48 hours, as for renewals. The server also refuses a sync from the future.
 * The browser cannot tell a small difference of clocks from that, so it only checks the age.
 */
export function freshSync(synced: string | null | undefined, now: number) {
  const at = Date.parse(synced ?? "")
  return Number.isFinite(at) && now - at <= 48 * 3_600_000
}

/**
 * The rows of the window filter as they hold at `now`. A deadline that has passed drops its row, and once the sync is older than
 * 48 hours, or the answer said so, no row counts as open: this also holds for an answer that stays on screen because the
 * refresh failed. `syncNeeded` says why the list is empty.
 */
export function returnWindowRows<T extends Subscription>(rows: T[], now: number, synced: string | null | undefined, syncNeeded = false) {
  const stale = syncNeeded || !freshSync(synced, now)
  return { syncNeeded: stale, rows: stale ? [] : rows.filter(item => matchesReturnWindow(item, now, synced)) }
}

/** Used where the list is filtered in the browser. Old data never counts as an open window. */
export function matchesReturnWindow(item: Subscription, now: number, synced: string | null | undefined) {
  const deadline = Date.parse(item.cancellationAllowedUntilDate ?? "")
  return item.status?.trim().toLowerCase() === "active" && freshSync(synced, now) && Number.isFinite(deadline) && deadline > now
}

export function renewalSort(item: Subscription) {
  const end = Date.parse(item.termEnd ?? "")
  return item.noEndDate || !Number.isFinite(end) ? null : end
}

export function renewalLabel(item: Subscription) {
  if (item.noEndDate) return "No end date"
  const end = renewalSort(item)
  if (end == null) return "Unknown"
  const action = item.autoRenewEnabled == null ? "Term ends" : item.autoRenewEnabled ? "Renews" : "Ends"
  return `${action} ${formatDate(end)}`
}

export function cancellationLabel(item: Subscription, now: number) {
  const deadline = Date.parse(item.cancellationAllowedUntilDate ?? "")
  // Without a term there is nothing to cancel by a date, as with Azure.
  if (!Number.isFinite(deadline)) return renewalSort(item) == null ? null : "Cancellation deadline unknown"
  return deadline > now ? `Can be cancelled until ${formatDateTime(deadline)}` : "Cancellation period ended"
}

export function changeNotice(item: Subscription, action: string, quantity: string, now: number) {
  const reduction = action === "change_quantity" && item.quantity != null && Number(quantity) > 0 && Number(quantity) < item.quantity
  if (action !== "cancel" && !reduction) return null
  const deadline = Date.parse(item.cancellationAllowedUntilDate ?? "")
  const label = !Number.isFinite(deadline) ? "Cancellation deadline unknown."
    : deadline > now ? `The subscription cancellation period is open until ${formatDateTime(deadline)}.`
    : "Cancellation period ended. Changes usually have to wait until renewal."
  const seats = reduction ? " Seats added mid-term have a separate seven-day rule for reductions." : ""
  return `${label}${seats} The partner decides whether and when the change is possible.`
}

export function matchesRenewal(item: Subscription, filter: RenewalFilter, now: number) {
  const end = renewalSort(item)
  if (item.status?.trim().toLowerCase() !== "active" || item.isAzurePlan || end == null) return false
  const days = viennaDayNumber(end) - viennaDayNumber(now)
  if (days < 0 || days > (Number(filter) || 30)) return false
  if (filter === "ending") return item.autoRenewEnabled === false
  if (filter !== "renewing") return true
  const duration = /^P(\d+)([MY])$/i.exec(item.termDuration?.trim() ?? "")
  return item.autoRenewEnabled === true && !!duration && Number(duration[1]) > (duration[2].toUpperCase() === "Y" ? 0 : 1)
}

/** Matches the keys of the attention API: the subscription and the Vienna day its term ends. */
export function termKey(item: Subscription) {
  const day = new Date(viennaDayNumber(renewalSort(item)!) * 86_400_000).toISOString().slice(0, 10)
  return `${item.partnerCenterSubscriptionId}:${day}`
}
