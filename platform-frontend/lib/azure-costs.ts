import { escapeExportCsvCell } from "./csv-export.ts"

export type Amount = { name: string; id?: string | null; total: number | null; cost?: number }
export type Usage = {
  month: string | null; months: string[]; dataThrough: string; lastSyncedAt: string; stale: boolean; currency: string
  total: number | null; previousTotal: number | null; days: Amount[]; subscriptions: Amount[]; services: Amount[]
  markupPercent?: number | null; cost?: number; previousCost?: number | null
}

export function canLoadCosts(roles: readonly string[], azure: boolean, billing: boolean) {
  return roles.includes("Partner.Admin") || (azure && billing && (roles.includes("Customer.Admin") ||
    (roles.includes("Customer.BillingReader") && (roles.includes("Customer.Viewer") || roles.includes("Customer.LicenseManager")))))
}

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
    ["Subscription", data.subscriptions], ["Service", data.services]] as [string, Amount[]][]) {
    for (const item of items) rows.push([data.month!, data.dataThrough, "Provisional", data.lastSyncedAt.slice(0, 10), data.currency,
      group, item.name, item.id ?? "", ...(admin ? [item.cost ?? "", data.markupPercent ?? ""] : []), item.total ?? ""])
  }
  // Credits stay numbers. Only text needs protection against formulas.
  return rows.map(row => row.map(cell => typeof cell === "number" ? String(cell) : escapeExportCsvCell(cell)).join(",")).join("\r\n")
}
