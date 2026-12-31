import { escapeExportCsvCell } from "./csv-export.ts"
import { date } from "./billing.ts"
import { ADMIN_PREFIX } from "./navigation.ts"

export type Forecast = {
  through: string | null; monthDays: number; total: number | null; cost?: number
  from?: string | null; missingDays?: number; withoutProjection?: number
  reason: "off" | "stale" | "failed" | "unpriced" | "tooEarly" | null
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
}

export function forecastReason(reason: Forecast["reason"], month: string) {
  if (reason === "tooEarly") return `The first forecast is available after the update on ${date(month + "-10")} (UTC).`
  return reason ? "No month-end forecast. " + (unavailable[reason] ?? "Usage is incomplete.") : null
}

export function forecastCoverage({ from, withoutProjection = 0, missingDays = 0 }: Forecast, single: boolean) {
  const notes = []
  if (withoutProjection) {
    notes.push(single ? "The first usage this month is too recent for a projection. Only the amount so far is included."
      : `The total includes ${withoutProjection} ${withoutProjection === 1 ? "subscription" : "subscriptions"} at the amount so far, because the first usage this month is too recent for a projection.`)
  } else if (single && from && !from.endsWith("-01")) {
    notes.push(`This subscription’s average starts on ${date(from)}.`)
  }
  if (missingDays) {
    const days = `${missingDays} ${missingDays === 1 ? "day" : "days"}`
    notes.push(single ? `This subscription has ${days} without recorded usage. Each counts as zero.`
      : `Across subscriptions, ${days} without recorded usage ${missingDays === 1 ? "counts" : "count"} as zero. Each subscription is counted separately.`)
  }
  return notes.join(" ")
}

export function forecastMethod({ from, through, monthDays, cost, total, reason }: Forecast) {
  if (reason || !from || !through || (total == null && cost == null)) return null
  const remaining = monthDays - Number(through.slice(-2))
  return `Sample from ${date(from)} to ${date(through)} (UTC), starting with each subscription’s first usage. ` +
    "We skip the update day and the two days before it. A service counts as recurring if it has charges on two or more sample days. " +
    `We add the daily average for the remaining ${remaining} days, less recurring charges already reported for those days. ` +
    "Credits and one-off charges count once. Changes in usage or late reports can make the forecast less reliable."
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
