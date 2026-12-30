import { money, month, recurringTotals, validQuantity, type RecurringPrice } from "./billing.ts"
import type { LicenseSubscriptionSummaryItem } from "../types/customers"

export type SeatSelection = { subscriptionId: string; currentQuantity: number; quantity: number }
export type SeatPrice = { subscriptionId: string; quantity: number; billingCycle: string | null; unitPrice: number | null }
export type SeatPrices = { currency: string; items: SeatPrice[] }
export type RequestEstimate = {
  listMonth: string | null; currency: string; billingCycle: string | null
  seats: number | null; total: number | null; partnerCost: number | null
}

export function seatSelection(action: string, quantity: number, item?: LicenseSubscriptionSummaryItem): SeatSelection | null {
  if (action !== "change_quantity" || !item?.quantity || item.quantity < 1 || item.isUsageBased || item.isAzurePlan ||
      !validQuantity(quantity) || quantity <= item.quantity) return null
  return { subscriptionId: item.id, currentQuantity: item.quantity, quantity }
}

export async function readSeatPrices(customerId: string, items: SeatSelection[], signal: AbortSignal, send = fetch) {
  const prices: SeatPrices = { currency: "", items: [] }
  for (let start = 0; start < items.length; start += 100) {
    const batch = items.slice(start, start + 100)
    const response = await send(`/api/v1/customers/${encodeURIComponent(customerId)}/billing/seat-prices`, {
      method: "POST", cache: "no-store", signal, headers: { "Content-Type": "application/json" }, body: JSON.stringify(batch),
    })
    if (!response.ok) return null
    const part: SeatPrices = await response.json()
    if (!part?.currency || prices.currency && prices.currency !== part.currency || !Array.isArray(part.items) ||
        part.items.length !== batch.length || part.items.some((row, i) => row?.subscriptionId !== batch[i].subscriptionId ||
          row.quantity !== batch[i].quantity || row.unitPrice !== null && !Number.isFinite(row.unitPrice))) return null
    prices.currency = part.currency
    prices.items.push(...part.items)
  }
  return prices
}

function period(plan: string | null) {
  return plan === "ANNUAL" ? "year" : plan === "TRIENNIAL" ? "3 years" : plan === "MONTHLY" ? "month" : null
}

export function seatAmount(prices: SeatPrices, selection: SeatSelection): RecurringPrice {
  const row = prices.items.find(item => item.subscriptionId === selection.subscriptionId && item.quantity === selection.quantity)
  const cycle = period(row?.billingCycle ?? null)
  return row?.unitPrice == null || !cycle ? null :
    { currency: prices.currency, period: cycle, amount: row.unitPrice * (selection.quantity - selection.currentQuantity) }
}

export function cartEstimate(lines: RecurringPrice[]) {
  const { totals, unpriced } = recurringTotals(lines)
  const warning = !unpriced ? null : lines.length === 1 ? "This item has no price. The total is incomplete."
    : `${unpriced} of ${lines.length} items ${unpriced === 1 ? "has" : "have"} no price. The total is incomplete.`
  return { totals, warning }
}

export const noSaving = "No savings estimated. Any refund depends on the return window."
export const listNote = "Today’s list price may differ from the price at request time or for the running term."

export function estimateText(estimate: RequestEstimate, addition: boolean) {
  const { listMonth, seats, total, partnerCost, currency, billingCycle } = estimate
  if (seats === 0) return ["No additional seats needed at the current quantity. No savings estimated."]
  if (!listMonth) return ["No price list for this month."]
  const cycle = period(billingCycle)
  const price = (amount: number) => `${money(amount, currency)} per ${cycle}`
  return [
    total == null || !cycle ? "Selling price on request." : `Selling price ${price(total)} excl. VAT.`,
    ...(partnerCost != null && cycle ? [`Partner cost ${price(partnerCost)} excl. VAT.`] : []),
    `${seats ? `${seats} ${addition ? "added " : ""}${seats === 1 ? "seat" : "seats"} · ` : ""}Price list ${month(listMonth)}`,
    listNote,
  ]
}
