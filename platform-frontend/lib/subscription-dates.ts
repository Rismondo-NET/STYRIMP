import type { LicenseSubscriptionSummaryItem as Subscription } from "../types/customers"
import { formatDate, formatDateTime, viennaDayNumber } from "./datetime.ts"

export const renewalFilters = {
  "30": "Due within 30 days",
  "60": "Due within 60 days",
  "90": "Due within 90 days",
  ending: "Auto-renew off, 30 days",
  renewing: "Long terms, auto-renew on, 30 days",
}

export type RenewalFilter = keyof typeof renewalFilters

export function renewalSort(item: Subscription) {
  const end = Date.parse(item.termEnd ?? "")
  return item.noEndDate || !Number.isFinite(end) ? null : end
}

export function renewalLabel(item: Subscription) {
  if (item.noEndDate) return "No end date"
  const end = renewalSort(item)
  const date = end == null ? "Unknown" : `Term ends ${formatDate(end)}`
  if (item.autoRenewEnabled == null) return date
  return `${date} · Auto-renew ${item.autoRenewEnabled ? "on" : "off"}`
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
