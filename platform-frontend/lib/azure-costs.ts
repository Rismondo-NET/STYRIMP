import { escapeExportCsvCell } from "./csv-export.ts"
import { date } from "./billing.ts"
import { ADMIN_PREFIX } from "./navigation.ts"

export type Forecast = {
  through: string | null; monthDays: number; total: number | null; cost?: number
  reason: "off" | "stale" | "failed" | "unpriced" | "tooEarly" | "partial" | "gap" | null
}
export type Amount = { name: string; id?: string | null; total: number | null; cost?: number; forecast?: Forecast }
export type Usage = {
  month: string | null; months: string[]; dataThrough: string; lastSyncedAt: string; stale: boolean; currency: string
  total: number | null; previousTotal: number | null; days: Amount[]; subscriptions: Amount[]; services: Amount[]
  subscriptionId?: string | null; portalVisible?: boolean; forecast?: Forecast | null
  markupPercent?: number | null; cost?: number; previousCost?: number | null
}

const unavailable = {
  off: "Azure usage sync is off.",
  failed: "The usage sync failed. Wait for a successful update.",
  stale: "Usage is out of date. Wait for a fresh update.",
  unpriced: "Pricing is unavailable.",
  tooEarly: "We need seven full days of usage, allowing two more days for late reports.",
  partial: "A subscription has no usage recorded at the start of the month.",
  gap: "A subscription is missing one or more days of usage.",
}

export function forecastReason(reason: Forecast["reason"]) {
  return reason ? "No month-end forecast. " + (unavailable[reason] ?? "Usage is incomplete.") : null
}

export function forecastMethod({ through, monthDays }: Forecast) {
  if (!through) return null
  const days = Number(through.slice(-2))
  const start = through.slice(0, 8) + "01"
  return `Average daily usage charges from ${date(start)} to ${date(through)} (${days} UTC days) × ${monthDays} days. ` +
    "We skip the UTC update day and the two days before it. Net credits and recognised purchases count once. " +
    "Forecasts assume steady usage and are less reliable early in the month. Unrecognised one-off charges can inflate them."
}

export type CostQuery = { customerId?: string | string[]; tab?: string; month?: string; subscriptionId?: string }

export function azureBillingUrl(admin: boolean, query: CostQuery, preview = false) {
  const params = new URLSearchParams({ tab: "azure" })
  const ids = query.customerId
  if (ids !== undefined) for (const id of Array.isArray(ids) ? ids : [ids]) params.append("customerId", id)
  if (query.month) params.set("month", query.month)
  if (query.subscriptionId) params.set("subscriptionId", query.subscriptionId)
  const path = preview ? `/preview/${admin ? "admin" : "customer"}-billing` : admin ? `${ADMIN_PREFIX}/billing` : "/billing"
  return path + "?" + params
}

export const reportSubscriptions = (data: Usage) =>
  data.subscriptionId ? data.subscriptions.filter(item => item.id === data.subscriptionId) : data.subscriptions

export function dailyBars(values: number[]) {
  const high = Math.max(0, ...values)
  const low = Math.min(0, ...values)
  const scale = 100 / (high - low || 1)
  const zero = high * scale
  return { zero, bars: values.map(value => ({ y: zero - Math.max(value, 0) * scale, height: Math.abs(value) * scale })) }
}

export function usageCsv(data: Usage, admin: boolean) {
  const rows: (string | number)[][] = [["Month", "Data through", "State", "Updated", "Currency", "Group", "Name", "Subscription ID",
    ...(admin ? ["Microsoft cost", "Markup (%)"] : []), "Estimated price before tax"]]
  for (const [group, items] of [["Month", [{ name: data.month!, total: data.total, cost: data.cost }]], ["Day", data.days],
    ["Subscription", reportSubscriptions(data)], ["Service", data.services]] as [string, Amount[]][]) {
    for (const item of items) rows.push([data.month!, data.dataThrough, "Provisional", data.lastSyncedAt.slice(0, 10), data.currency,
      group, item.name, item.id ?? "", ...(admin ? [item.cost ?? "", data.markupPercent ?? ""] : []), item.total ?? ""])
  }
  // Credits stay numbers. Only text needs protection against formulas.
  return rows.map(row => row.map(cell => typeof cell === "number" ? String(cell) : escapeExportCsvCell(cell)).join(",")).join("\r\n")
}
