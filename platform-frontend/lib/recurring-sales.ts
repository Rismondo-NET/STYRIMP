import { count, cycle, date, money, percent } from "./billing.ts"
import { escapeExportCsvCell } from "./csv-export.ts"

export type SalesTotal = {
  currency: string; billingCycle: string; subscriptions: number; unpriced: number
  sellingPrice: number | null; partnerCost: number | null; margin: number | null; marginPercent: number | null
  costWithoutSellingPrice: number | null
}
type SalesCustomer = {
  id: string; name: string; markupMissing: boolean; subscriptionsReadAt: string | null; lastSyncStatus: string | null
  inventoryStale: boolean; incomplete: boolean; unpriced: number; totals: SalesTotal[]
}
export type RecurringSales = { asOf: string; customers: SalesCustomer[]; totals: SalesTotal[]; incomplete: boolean; unpriced: number; notIncluded: number }
export type SalesRow = { id: string; customer: SalesCustomer; total: SalesTotal | null; inventory: string; state: string; period: string }

export function salesPeriod(t: SalesTotal) {
  return `${cycle(t.billingCycle)} · ${t.currency}`
}

// A missing price affects its own cycle. An outdated inventory can hide subscriptions in every cycle.
export const incompleteTotal = (total: SalesTotal, inventoryStale: boolean) => total.unpriced > 0 || inventoryStale

export function inventoryAge(asOf: string, customer: SalesCustomer) {
  const failed = customer.lastSyncStatus === "failed" || customer.lastSyncStatus === "error"
  const minutes = customer.subscriptionsReadAt ? Math.floor((Date.parse(asOf) - Date.parse(customer.subscriptionsReadAt)) / 60000) : null
  if (minutes !== null && minutes < 0) return "Out of date"
  const age = minutes === null ? "Never synced" : minutes < 1 ? "Just now" : minutes < 60 ? `${minutes} min ago`
    : minutes < 1440 ? `${Math.floor(minutes / 60)} h ago` : `${Math.floor(minutes / 1440)} d ago`
  return failed ? `${age} · Sync failed` : minutes !== null && customer.inventoryStale ? `${age} · Out of date` : age
}

// Keep customers without subscriptions, including those whose first sync has yet to succeed.
export function salesRows(report: RecurringSales): SalesRow[] {
  return report.customers.flatMap(customer => {
    const inventory = inventoryAge(report.asOf, customer)
    return (customer.totals.length ? customer.totals : [null]).map(total => ({
      id: JSON.stringify([customer.id, total?.currency, total?.billingCycle]), customer, total, inventory,
      state: !total ? customer.incomplete ? "Incomplete" : "No subscriptions" : incompleteTotal(total, customer.inventoryStale) ? "Incomplete" : "Priced",
      period: total ? salesPeriod(total) : customer.subscriptionsReadAt ? "No active subscriptions" : "Inventory unavailable",
    }))
  })
}

export const amount = (t: SalesTotal | null, field: "sellingPrice" | "partnerCost" | "margin" | "costWithoutSellingPrice") =>
  t?.[field] == null ? "—" : money(t[field], t.currency)
export const rate = (t: SalesTotal | null) => t?.marginPercent == null ? "—" : percent(t.marginPercent)
export const missing = (r: SalesRow) => r.total ? count(r.total.unpriced) : r.customer.subscriptionsReadAt ? "0" : "—"

export const salesFields = {
  name: "Customer", sellingPrice: "Selling price", partnerCost: "Partner cost", margin: "Margin", marginPercent: "Margin %",
  unpriced: "Unpriced", inventory: "Last read", markup: "Markup", subscriptions: "Subscriptions", costWithoutSellingPrice: "Cost without a selling price",
}

// Preserve the chosen column order, always carrying the cycle and the completeness of each estimate.
export function salesCsv(rows: SalesRow[], keys: string[], asOf: string) {
  const fields = keys.filter(key => Object.hasOwn(salesFields, key)) as (keyof typeof salesFields)[]
  const header = [...fields.map(key => salesFields[key]), "Currency", "Billing cycle", "Customer estimate", "Customer unpriced",
    "Last successful read (Vienna)", "Current list estimate excl. VAT (Vienna)"]
  const lines = rows.map(r => {
    const emptyCount = r.customer.subscriptionsReadAt ? 0 : null
    const values = { name: r.customer.name, sellingPrice: r.total?.sellingPrice, partnerCost: r.total?.partnerCost, margin: r.total?.margin,
      marginPercent: r.total?.marginPercent, unpriced: r.total?.unpriced ?? emptyCount, inventory: r.inventory,
      markup: r.customer.markupMissing ? "Missing" : "Set", subscriptions: r.total?.subscriptions ?? emptyCount, costWithoutSellingPrice: r.total?.costWithoutSellingPrice }
    return [...fields.map(key => values[key]), r.total?.currency, r.total && cycle(r.total.billingCycle), r.state,
      r.total || r.customer.subscriptionsReadAt ? r.customer.unpriced : null,
      r.customer.subscriptionsReadAt && date(r.customer.subscriptionsReadAt, true), date(asOf, true)]
  })
  return [header, ...lines].map(line => line.map(value => typeof value === "number" ? String(value) : escapeExportCsvCell(value ?? "")).join(",")).join("\r\n")
}
