import { customers } from "./partner-invoices"
import {
  chosenMonths, monthsWithData,
  type BilledHistory, type Frequency, type HistoryMonth, type HistoryRow, type HistorySide, type HistoryTotal, type MonthState,
} from "@/lib/billed-history"

// Fictional customers, products and invoices. Nothing here exists at Microsoft. The preview "today" is 30.12.2026.
export const today = new Date("2026-12-30T12:00:00Z")
const window = Array.from({ length: 24 }, (_, i) => new Date(Date.UTC(2025, i, 1)).toISOString().slice(0, 7))
const states: Record<string, MonthState> = Object.fromEntries(window.map((month): [string, MonthState] =>
  [month, month < "2025-11" ? "none" : month === "2026-01" || month === "2026-12" ? "unverified" : "data"]))
const usdMonths = new Set(["2026-11"])

type Charge = { type: string; amount: number; quantity: number | null; reason?: string }
type Product = { currency: string; frequency: Frequency; productId: string; skuId: string; name: string; sku: string; charges: (month: string) => Charge[] }
const monthIndex = (month: string) => window.indexOf(month) - 10
const regular = (amount: number, quantity: number): Charge[] => [{ type: "cycleCharge", amount, quantity }]

const catalog: Product[] = [
  { currency: "EUR", frequency: "monthly", productId: "FICT-P1", skuId: "1", name: "Fictional Nimbus Suite", sku: "Standard",
    charges: month => regular((20 + monthIndex(month)) * 11.25, 20 + monthIndex(month)) },
  { currency: "EUR", frequency: "monthly", productId: "FICT-P2", skuId: "2", name: "Fictional Finch Studio", sku: "Premium",
    charges: month => month === "2026-11"
      ? [...regular(135, 6), { type: "addQuantity", amount: 31.5, quantity: 2 }, { type: "cycleCharge", amount: -22.5, quantity: 1, reason: "Seat removed in the grace period" }]
      : regular(135, 6) },
  { currency: "EUR", frequency: "monthly", productId: "FICT-P3", skuId: "3", name: "Fictional Cirrus Archive", sku: "Basic",
    charges: month => month < "2026-11" ? regular(18.37, 3) : [] },
  { currency: "EUR", frequency: "once", productId: "FICT-P2", skuId: "2", name: "Fictional Finch Studio", sku: "Premium",
    charges: month => month === "2026-11" ? [{ type: "renew", amount: 1620, quantity: 12 }] : [] },
  { currency: "EUR", frequency: "other", productId: "FICT-P7", skuId: "1", name: "Fictional Setup Service", sku: "One time",
    charges: month => month === "2026-11" ? [{ type: "new", amount: 49, quantity: 1 }] : [] },
  { currency: "USD", frequency: "monthly", productId: "FICT-P1", skuId: "1", name: "Fictional Nimbus Suite", sku: "Standard",
    charges: month => usdMonths.has(month) ? regular(82.5, 8) : [] },
]

const round = (value: number) => Math.round(value * 100) / 100
const isRegular = (type: string) => ["new", "renew", "cyclecharge"].includes(type.toLowerCase())

function side(charges: Charge[]): HistorySide {
  const credits = charges.filter(c => c.amount < 0 || c.reason)
  const changes = charges.filter(c => !(c.amount < 0 || c.reason) && !isRegular(c.type))
  const counted = charges.filter(c => !(c.amount < 0 || c.reason) && isRegular(c.type) && c.quantity != null)
  return {
    amount: round(charges.reduce((sum, c) => sum + c.amount, 0)), lines: charges.length,
    credit: round(credits.reduce((sum, c) => sum + c.amount, 0)), creditLines: credits.length,
    change: round(changes.reduce((sum, c) => sum + c.amount, 0)), changeLines: changes.length,
    quantity: counted.length ? counted.reduce((sum, c) => sum + c.quantity!, 0) : null,
  }
}

function months(state?: string): HistoryMonth[] {
  return window.map(month => {
    const kind = state === "empty" ? "none" : states[month]
    const verified = kind === "data"
    return { month, state: kind, invoices: kind === "none" ? 0 : verified && usdMonths.has(month) ? 2 : kind === "unverified" ? 1 : month === "2026-10" ? 2 : 1,
      unverified: kind === "unverified" ? 1 : month === "2026-10" ? 1 : 0, currencies: !verified ? [] : usdMonths.has(month) ? ["EUR", "USD"] : ["EUR"], soFar: false }
  })
}

/** The answer of the history route for fictional data, with the same rules as the route. `state` shapes the case. */
export function historyFixture(query: { from?: string; to?: string; state?: string }): BilledHistory {
  const list = months(query.state)
  const customerId = customers[0].id
  const choice = chosenMonths(query, today)
  const latest = monthsWithData(list).slice(-2).map(month => month.month)
  const [from, to] = choice.from && choice.to ? [choice.from, choice.to] : latest.length === 2 ? latest : [null, null]
  if (!from || !to) return { customerId, from: null, to: null, months: list, rows: [], totals: [], truncated: false, omitted: 0, unassigned: [] }
  const usable = (month: string) => list.find(item => item.month === month)?.state === "data"
  const first = list.find(item => item.month === from), second = list.find(item => item.month === to)
  let rows: HistoryRow[] = []
  let totals: HistoryTotal[] = []
  if (usable(from) && usable(to)) {
    const has = (month: HistoryMonth | undefined, currency: string) => month?.currencies.includes(currency) === true
    rows = catalog.flatMap((product): HistoryRow[] => {
      const left = has(first, product.currency) ? side(product.charges(from)) : null
      const right = has(second, product.currency) ? side(product.charges(to)) : null
      if (!(left?.lines || right?.lines)) return []
      return [{ currency: product.currency, frequency: product.frequency, productId: product.productId, skuId: product.skuId,
        productName: product.name, skuName: product.sku, from: left, to: right, difference: left && right ? round(right.amount - left.amount) : null }]
    })
    if (query.state === "large") rows.push(...Array.from({ length: 494 }, (_, i): HistoryRow => ({
      currency: "EUR", frequency: "monthly", productId: `FICT-X${String(i).padStart(3, "0")}`, skuId: "1", productName: `Fictional Product ${i + 1}`, skuName: "Standard",
      from: side(regular(10, 1)), to: side(regular(10 + (i % 5), 1)), difference: i % 5,
    })))
    const keys = [...new Set(rows.map(row => `${row.currency}:${row.frequency}`))]
    totals = keys.map((key): HistoryTotal => {
      const [currency, frequency] = key.split(":") as [string, Frequency]
      const own = rows.filter(row => row.currency === currency && row.frequency === frequency)
      const sum = (pick: (row: HistoryRow) => HistorySide | null) => own.some(row => pick(row) == null) ? null : round(own.reduce((total, row) => total + pick(row)!.amount, 0))
      const left = sum(row => row.from), right = sum(row => row.to)
      return { currency, frequency, from: left, to: right, fromLines: own.reduce((n, row) => n + (row.from?.lines ?? 0), 0),
        toLines: own.reduce((n, row) => n + (row.to?.lines ?? 0), 0), difference: left == null || right == null ? null : round(right - left) }
    })
    rows.sort((a, b) => Math.abs(b.difference ?? 0) - Math.abs(a.difference ?? 0))
  }
  const large = query.state === "large"
  return {
    customerId, from, to, months: list, rows, totals, truncated: large && rows.length > 0, omitted: large && rows.length > 0 ? 37 : 0,
    unassigned: [from, to].includes("2026-11") && usable(from) && usable(to)
      ? [{ month: "2026-11", lines: 6, invoices: 2, numbers: ["INV-FIC-202611A", "INV-FIC-202611B"] }] : [],
  }
}
