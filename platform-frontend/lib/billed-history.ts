import { invoices, monthLabel } from "./partner-invoices.ts"
import { money } from "./billing.ts"

/** What Microsoft billed the partner for one customer, month by month. Partner administrators only. */
export type Frequency = "monthly" | "once" | "other"
export type MonthState = "data" | "unverified" | "none"
export type HistoryMonth = { month: string; state: MonthState; invoices: number; unverified: number; currencies: string[]; soFar: boolean }
export type HistorySide = {
  amount: number; lines: number; credit: number; creditLines: number; change: number; changeLines: number; quantity: number | null
}
export type HistoryRow = {
  currency: string; frequency: Frequency; productId: string; skuId: string; productName: string; skuName: string
  /** Null when the month has no verified invoice in this currency. */
  from: HistorySide | null; to: HistorySide | null; difference: number | null
}
export type HistoryTotal = {
  currency: string; frequency: Frequency; from: number | null; to: number | null; fromLines: number; toLines: number; difference: number | null
}
export type Unassigned = { month: string; lines: number; invoices: number; numbers: string[] }
export type BilledHistory = {
  customerId: string; from: string | null; to: string | null; months: HistoryMonth[]; rows: HistoryRow[]; totals: HistoryTotal[]
  truncated: boolean; omitted: number; unassigned: Unassigned[]
}

export const historyPath = (customerId: string, from?: string, to?: string) =>
  `${invoices}/customers/${encodeURIComponent(customerId)}/history${from && to ? `?${new URLSearchParams({ from, to })}` : ""}`

export const frequencyLabels: Record<Frequency, string> = { monthly: "Monthly", once: "Billed once", other: "One-time or other" }
export const frequencyNotes: Record<Frequency, string> = {
  monthly: "Billed every month.",
  once: "Yearly or three-year charges billed in full when they start or renew. Never compared with monthly charges.",
  other: "Charges Microsoft bills neither monthly nor yearly, or that have no billing frequency.",
}

export const validChoice = (value: string | undefined): value is string => !!value && /^\d{4}-(0[1-9]|1[0-2])$/.test(value)

/** The two months an address asks for. Both or none, two different months of the 24 kept, the earlier one first. Anything else is dropped. */
export function chosenMonths(query: { from?: string; to?: string }, now = new Date()) {
  const { from, to } = query
  if (from === undefined && to === undefined) return { from: undefined, to: undefined, invalid: false }
  // The same UTC months as the route. An old bookmark leaves them one day.
  const month = (ago: number) => new Date(Date.UTC(now.getUTCFullYear(), now.getUTCMonth() - ago, 1)).toISOString().slice(0, 7)
  const valid = validChoice(from) && validChoice(to) && from < to && from >= month(23) && to <= month(0)
  return valid ? { from, to, invalid: false } : { from: undefined, to: undefined, invalid: true }
}

export const monthStateText: Record<MonthState, string> = { data: "Has data", unverified: "Not verified", none: "No data" }

/** One month in the lists to choose from, with what is known about it. */
export const monthOption = (month: HistoryMonth) =>
  `${monthLabel(month.month)}${month.soFar ? " (so far)" : ""} · ${monthStateText[month.state]}`

/** The one line that says what STYRIMP has for a month. A month without a verified invoice is never shown as zero. */
export function monthStatus(month: HistoryMonth) {
  const name = monthLabel(month.month)
  const open = month.soFar ? " Invoices of this month may not all be issued yet." : ""
  if (month.state === "none") return `${name}: No data. STYRIMP has imported no invoice issued in this month.`
  if (month.state === "unverified") return `${name}: Not verified. ${plural(month.unverified, "invoice")} imported but not matched to Microsoft's list. ${month.unverified === 1 ? "It is" : "They are"} left out.`
  const left = month.unverified ? ` ${plural(month.unverified, "more invoice")} not verified and left out.` : ""
  return `${name}: ${plural(month.invoices - month.unverified, "verified invoice")} in ${month.currencies.join(", ")}.${left}${open}`
}

export const plural = (value: number, noun: string) => `${value.toLocaleString("de-AT")} ${noun}${value === 1 ? "" : "s"}`

/** What a cell shows for one month: the amount, or why there is none. Zero is only shown for a month that has invoices. */
export function sideText(side: HistorySide | null, currency: string) {
  if (!side) return "No data"
  return side.lines === 0 ? "Not billed" : money(side.amount, currency)
}
export const quantityText = (side: HistorySide | null) => !side ? "No data" : side.quantity == null ? "—"
  : side.quantity.toLocaleString("de-AT", { maximumFractionDigits: 4 })
export const differenceText = (value: number | null, currency: string) =>
  value == null ? "No data" : (value > 0 ? "+" : "") + money(value, currency)

export type HistoryTableRow = HistoryRow & { id: string; name: string }
export function historyRows(history: Pick<BilledHistory, "rows">): HistoryTableRow[] {
  return history.rows.map((row, index) => ({
    ...row, id: `${row.currency}:${row.frequency}:${row.productId}:${row.skuId}:${index}`,
    name: row.productName || row.productId || "Unknown product",
  }))
}

/** The months that have verified invoices. */
export const monthsWithData = (months: readonly HistoryMonth[]) => months.filter(month => month.state === "data")

/** Whether a chosen month can be compared at all. */
export const comparable = (history: Pick<BilledHistory, "from" | "to" | "months">) => {
  const state = (month: string | null) => history.months.find(item => item.month === month)?.state
  return state(history.from) === "data" && state(history.to) === "data"
}
