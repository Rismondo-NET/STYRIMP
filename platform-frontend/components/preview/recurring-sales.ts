import type { RecurringSales, SalesTotal } from "@/lib/recurring-sales"

export function sampleSales(customers: { id: string; name: string }[], state?: string): RecurringSales | null {
  if (state === "error") return null
  const asOf = "2026-12-27T09:00:00Z"
  const monthly: SalesTotal = { currency: "EUR", billingCycle: "MONTHLY", subscriptions: 2, unpriced: 1,
    sellingPrice: 270, partnerCost: 240, margin: 30, marginPercent: 11.11, costWithoutSellingPrice: null }
  const annual: SalesTotal = { ...monthly, billingCycle: "ANNUAL", subscriptions: 1, unpriced: 0, sellingPrice: 810, partnerCost: 720, margin: 90 }
  const totals = customers.length && state !== "unsynced" ? [annual, monthly] : []
  return {
    asOf, notIncluded: state === "not-included" ? 3 : 0, unpriced: totals.length ? 1 : 0, incomplete: !!customers.length, totals,
    customers: customers.map(({ id, name }, index) => ({
      id, name, totals: index ? [] : totals, markupMissing: false, incomplete: !index || !totals.length || state === "failed",
      unpriced: index || !totals.length ? 0 : 1, inventoryStale: !totals.length || state === "failed",
      subscriptionsReadAt: totals.length ? "2026-12-27T02:30:00Z" : null,
      lastSyncStatus: state === "failed" ? "failed" : totals.length ? "success" : null,
    })),
  }
}
