import { count, money, month, offerAmount, offerPriceLabel, recurringTotals, validQuantity, type OfferPrices, type OfferSelection, type RecurringPrice } from "./billing.ts"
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

type CartLine =
  | { kind: "purchase"; trial: boolean | null | undefined; offer?: OfferSelection; prices: OfferPrices | null | undefined }
  | { kind: "subscription"; action: string; quantity: number; item: LicenseSubscriptionSummaryItem | null | undefined; prices: SeatPrices | null | undefined }

type LinePrice = {
  unit: string | null; total: string | null
  amount?: RecurringPrice
  loading?: boolean; failed?: boolean; addition?: boolean
}

const empty: LinePrice = { unit: null, total: null }
const loading: LinePrice = { ...empty, loading: true }
const failed: LinePrice = { ...empty, unit: "Price unavailable", failed: true }
// Reloading cannot help here. The line counts as unpriced.
const unknown: LinePrice = { ...empty, unit: "Price on request", amount: null }
const formatTotal = (amount: RecurringPrice) => amount ? `${money(amount.amount, amount.currency)} per ${amount.period}` : null

/** For both the prerequisite read and the price read, undefined means pending and null means failed. */
export function cartLinePrice(line: CartLine): LinePrice {
  if (line.kind === "purchase") {
    if (line.trial === undefined) return loading
    if (line.trial === null) return failed
    if (line.trial) return { ...empty, unit: "Free trial" }
    if (!line.offer) return unknown
    if (!validQuantity(line.offer.quantity)) return empty
    if (line.prices === undefined) return loading
    if (line.prices === null) return failed
    const amount = offerAmount(line.prices, line.offer)
    return { unit: offerPriceLabel(line.prices, line.offer.product, line.offer.quantity), total: formatTotal(amount), amount }
  }

  const { action, quantity, item, prices } = line
  if (action === "cancel") return { ...empty, unit: noSaving }
  if (action !== "change_quantity" || !validQuantity(quantity)) return empty
  if (item === undefined) return loading
  if (item === null) return failed
  if (!item.quantity || item.quantity < 1) return unknown
  if (quantity < item.quantity) return { ...empty, unit: noSaving }
  const selection = seatSelection(action, quantity, item)
  if (!selection) return empty
  if (prices === undefined) return loading
  if (prices === null) return failed
  const amount = seatAmount(prices, selection)
  const added = quantity - item.quantity
  const label = `${count(added)} added ${added === 1 ? "seat" : "seats"}`
  return { unit: amount ? label : `${label} · Price on request`, total: formatTotal(amount), amount, addition: true }
}

export function cartSummary(lines: LinePrice[]) {
  if (lines.some(line => line.failed))
    return { totals: [], loading: false, warning: "Could not load prices. Reload to check the total.", additions: false }
  if (lines.some(line => line.loading)) return { totals: [], loading: true, warning: null, additions: false }
  const amounts = lines.flatMap(line => line.amount === undefined ? [] : [line.amount])
  return amounts.length ? { ...cartEstimate(amounts), loading: false, additions: lines.some(line => line.addition) } : null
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
