import type { PartnerInvoiceView } from "@/components/billing/PartnerInvoicesPage"
import { chosenMonths } from "@/lib/billed-history"
import { historyFixture, today } from "./billed-history"
import {
  closedMonths, lineFilters, validMonth,
  type Invoice, type InvoiceQuery, type InvoiceLine, type InvoicePage, type InvoiceSync, type Reconciliation, type SubscriptionCheck, type UnusualChange, type UnusualReport,
} from "@/lib/partner-invoices"

// Fictional partner, customers and invoices. Nothing here exists at Microsoft.
const id = (n: number) => `00000000-0000-4000-8000-${String(n).padStart(12, "0")}`
export const customers = [
  { id: id(11), name: "Contoso Manufacturing", tenantId: id(101) },
  { id: id(12), name: "Fabrikam Services", tenantId: id(102) },
  { id: id(13), name: "Northwind Research", tenantId: id(103) },
]
const unknownTenant = id(199)
const subscription = (customer: number, n: number) => `fict-sub-${customer}-${n}`

const months = Array.from({ length: 14 }, (_, i) => new Date(Date.UTC(2025, 10 + i, 5)).toISOString().slice(0, 10))
const sampleNumber = "INV-FIC-202611A"
export const invoiceList: Invoice[] = [
  ...months.map((day, i): Invoice => {
    const total = 4000 + i * 90 + (i === 12 ? 1800 : 0)
    return { invoiceNumber: `INV-FIC-${day.slice(0, 4)}${day.slice(5, 7)}A`, currency: "EUR", invoiceDate: day, lineCount: i === 12 ? 120 : 40 + i,
      subtotal: Math.round(total / 1.2 * 100) / 100, tax: Math.round(total / 6 * 100) / 100, total, importedAt: `${day}T04:12:00Z`,
      complete: i !== 13 && i !== 2, matchedAmount: i === 13 || i === 2 ? null : "total" as const,
      // Verified once, then Microsoft listed another amount: the verified lines are kept.
      ...(i === 2 && { wasVerified: true, listedAmount: `${total + 12}.5`, lineSum: `${total}`, comparedSum: "total" as const, difference: "12.5" }),
      // The newest one does not add up to the listed amount.
      ...(i === 13 && { listedAmount: `${total}.01`, lineSum: `${total}`, comparedSum: "total" as const, difference: "0.01" }) }
  }),
  { invoiceNumber: "INV-FIC-202611B", currency: "USD", invoiceDate: "2026-11-09", lineCount: 6, subtotal: 410, tax: 0, total: 410,
    importedAt: "2026-11-09T04:12:00Z", complete: true, matchedAmount: "subtotal" } satisfies Invoice,
].sort((a, b) => b.invoiceDate.localeCompare(a.invoiceDate))

const products = [["Fictional Nimbus Suite", "Standard", "FICT-P1"], ["Fictional Finch Studio", "Premium", "FICT-P2"], ["Fictional Cirrus Archive", "Basic", "FICT-P3"]]
const types = ["new", "renew", "cycleCharge", "cyclecharge", "cancelImmediate", "cycleCharge", "addQuantity", "FictionalSurcharge"]
const lineCount = 120
const sampleLines: InvoiceLine[] = Array.from({ length: lineCount }, (_, i) => {
  const customer = i % 11 === 10 ? null : customers[i % 3]
  const [productName, skuName, productId] = products[i % 3]
  const chargeType = types[i % types.length]
  const quantity = 5 + (i % 7) * 5
  const unit = [11.25, 22.5, 6.1234][i % 3]
  const subtotal = Math.round((chargeType === "cancelImmediate" ? -1 : 1) * quantity * unit * 100) / 100
  return {
    invoiceNumber: sampleNumber, lineNumber: i + 1, tenantId: customer?.tenantId ?? unknownTenant, customerId: customer?.id ?? null,
    subscriptionId: i % 17 === 16 ? "" : subscription(customer ? customers.indexOf(customer) + 1 : 9, i % 4),
    productId, skuId: `${i % 3}`, productName, skuName, chargeType, quantity, billableQuantity: quantity, effectiveUnitPrice: unit,
    subtotal, tax: Math.round(subtotal * 0.2 * 100) / 100, total: Math.round(subtotal * 1.2 * 100) / 100,
    chargeStart: "2026-11-01", chargeEnd: i % 5 === 0 ? "2026-11-30" : "2026-11-30", subscriptionStart: "2026-01-01", subscriptionEnd: "2026-12-31",
    term: "P1Y", billingFrequency: "monthly", orderDate: "2026-01-01T09:00:00Z",
    creditReason: chargeType === "cancelImmediate" ? "Cancelled within the grace period" : "", pricingCurrency: i % 13 === 12 ? "USD" : "EUR",
    exchangeRate: 1, adjustment: i % 29 === 28 ? "adjusted" : "",
  }
})

function matching(number: string, filters: ReturnType<typeof lineFilters>) {
  return number !== sampleNumber ? [] : sampleLines.filter(line => (!filters.customer || line.customerId === filters.customer) &&
    (!filters.tenant || line.tenantId === filters.tenant) && (!filters.subscription || line.subscriptionId === filters.subscription) &&
    (!filters.chargeType || line.chargeType.toLowerCase() === filters.chargeType.toLowerCase()))
}

export function invoicePage(number: string, query: InvoiceQuery): { data: InvoicePage | null; error: string | null } {
  const invoice = invoiceList.find(item => item.invoiceNumber === number)
  if (!invoice) return { data: null, error: "Invoice not found. Refresh the invoice list." }
  const filters = lineFilters(query)
  const rows = matching(number, filters)
  return { data: { invoice, page: 1, total: rows.length, lines: rows.slice(0, 50) }, error: null }
}

const check = (customer: number, n: number, result: SubscriptionCheck["result"], billed: number | null, expected: number | null, reason: string): SubscriptionCheck => ({
  subscriptionId: subscription(customer, n), result, billed, expected, delta: billed != null && expected != null ? Math.round((billed - expected) * 100) / 100 : null,
  tax: billed == null ? null : Math.round(billed * 0.2 * 100) / 100, tolerance: expected == null ? null : 0.05, reason,
})
export const sampleComparison: Reconciliation = {
  invoiceNumber: sampleNumber, currency: "EUR", result: "cannotCheck", reason: "At least one subscription lacks complete evidence.",
  customers: [
    { tenantId: customers[0].tenantId, result: "difference", reason: "At least one subscription exceeds the tolerance.", subscriptions: [
      check(1, 0, "match", 281.25, 281.25, "The billed amount equals the estimate within the tolerance."),
      check(1, 1, "difference", 562.5, 540, "The billed amount is higher than the estimate by more than the tolerance."),
      check(1, 2, "cannotCheck", 183.4, null, "Credits, adjustments and mid-cycle changes require the original billing events."),
    ] },
    { tenantId: customers[1].tenantId, result: "match", reason: "Every subscription is within tolerance.", subscriptions: [
      check(2, 0, "match", 112.5, 112.5, "The billed amount equals the estimate within the tolerance."),
    ] },
    { tenantId: customers[2].tenantId, result: "cannotCheck", reason: "At least one subscription lacks complete evidence.", subscriptions: [
      check(3, 0, "cannotCheck", 76.5, null, "No matching opening-day seat count. Monthly readings cannot date seat changes."),
      check(3, 1, "cannotCheck", 40, null, "The product, term, currency or billing plan cannot be confirmed."),
    ] },
    { tenantId: unknownTenant, result: "cannotCheck", reason: "At least one subscription lacks complete evidence.", subscriptions: [
      check(9, 0, "cannotCheck", 90, null, "This customer is not known to STYRIMP."),
    ] },
  ],
}

const lines = (customer: number, size: number): UnusualChange["lines"] => Array.from({ length: size }, (_, i) => ({
  invoiceNumber: sampleNumber, lineNumber: i + 1, chargeType: i === 0 ? "new" : i === 2 ? "cancelImmediate" : "cycleCharge", subtotal: Math.round((900 - i * 17) * 100) / 100,
  subscriptionId: subscription(customer, i % 3), productId: products[i % 3][2], skuId: `${i % 3}`,
}))
const changes: UnusualChange[] = [
  { customerId: customers[0].id, tenantId: customers[0].tenantId, currency: "EUR",
    cost: { current: 3120, median: 1480, delta: 1640, reason: "Costs are 111 % and 1.640,00 EUR above the median of the three months before." },
    seats: { current: 62, median: 40, delta: 22, reason: "22 more seats than the usual 40." }, baseline: "2026-09-01",
    contributions: [
      { subscriptionId: subscription(1, 1), productId: "FICT-P1", skuId: "0", chargeType: "new", delta: 1325 },
      { subscriptionId: subscription(1, 2), productId: "FICT-P2", skuId: "1", chargeType: "cycleCharge", delta: 360 },
      { subscriptionId: subscription(1, 0), productId: "FICT-P3", skuId: "2", chargeType: "cancelImmediate", delta: -45 },
    ], lines: lines(1, 32) },
  { customerId: customers[1].id, tenantId: customers[1].tenantId, currency: "EUR",
    cost: { current: 880, median: 410, delta: 470, reason: "Costs are 115 % and 470,00 EUR above the median of the three months before." },
    seats: null, baseline: null, contributions: [], lines: lines(2, 4) },
  { customerId: customers[2].id, tenantId: customers[2].tenantId, currency: "USD", cost: null,
    seats: { current: 15, median: 8, delta: 7, reason: "7 more seats than the usual 8." }, baseline: null, contributions: [], lines: lines(3, 2) },
]

export function unusualFixture(month: string, state?: string): UnusualReport {
  if (state === "incomplete" || month < "2026-08-01") return { complete: false, reason: "Refresh the list and import four consecutive closed invoice months.", changes: [] }
  if (state === "quiet") return { complete: true, reason: "Only customers with sufficient history are compared.", changes: [] }
  return { complete: true, reason: "Only customers with sufficient history are compared.", changes }
}

export function syncFixture(state?: string): InvoiceSync {
  const mismatch = state === "mismatch"
  const failed = state === "failed" || state === "permission" || mismatch
  const enabled = state !== "off"
  const none = state === "off" || state === "first"
  return {
    mismatches: mismatch || none || failed ? [] : invoiceList.flatMap(({ invoiceNumber, currency, invoiceDate, listedAmount, lineSum, comparedSum, difference, wasVerified = false }) =>
      listedAmount == null ? [] : [{ invoiceNumber, currency, invoiceDate, listedAmount, lineSum: lineSum!, comparedSum: comparedSum!, difference: difference!, wasVerified }]),
    enabled, revision: 4, problem: mismatch ? "invalid" : state === "permission" ? "permission" : state === "failed" ? "list" : null,
    state: !enabled ? "off" : failed ? "failed" : state === "first" ? "never" : state === "waiting" ? "waiting" : state === "running" ? "running" : "ok",
    ...(mismatch && {
      stage: "invoice", reason: "invoice-total.small.several",
      nextStep: "Check the reconciliation file in Partner Center. If the problem persists, send the support line.",
      diagnostic: "STYRIMP partner-invoice stage=invoice code=invalid:invoice-total.small.several",
    }),
    message: mismatch ? "Neither the total nor the subtotal matches Microsoft’s listed amount. The closer sum differs by up to 0.05 in the invoice currency (several lines)."
      : state === "permission" ? "Check the integration app and billing permission, then try again."
      : state === "failed" ? "The invoice list could not be read. Try again or enter an invoice number and date." : null,
    lastAttemptAt: none ? null : failed ? "2026-12-29T03:08:00Z" : "2026-12-30T03:08:00Z",
    lastSuccessAt: none || mismatch || state === "permission" ? null : "2026-12-30T03:08:00Z",
    nextAttemptAt: !enabled ? null : failed ? "2026-12-31T03:00:00Z" : "2026-12-31T03:00:00Z",
    pollAt: state === "waiting" ? "2099-01-01T00:00:00Z" : null, invoiceNumber: state === "running" ? "INV-FIC-202612A" : null,
  }
}

/** The data of one fictional view. `state` and the address of the view choose what the fixtures show. */
export function previewView(query: InvoiceQuery & { state?: string }): PartnerInvoiceView {
  const kept = typeof query.customerId === "string" && query.customerId ? new URLSearchParams({ customerId: query.customerId }).toString() : ""
  const empty = query.state === "off" || query.state === "first" || query.state === "failed" || query.state === "permission" || query.state === "mismatch"
  const list = empty ? [] : invoiceList
  const comparisons = Object.fromEntries(invoiceList.map(invoice => [invoice.invoiceNumber, invoice.invoiceNumber === sampleNumber ? sampleComparison
    : { ...sampleComparison, invoiceNumber: invoice.invoiceNumber, currency: invoice.currency, result: invoice.complete ? "match" as const : "cannotCheck" as const, customers: [] }]))
  const common = { kept, preview: true, directory: customers, comparisons }
  if (query.invoice) return { view: "invoice", number: query.invoice, part: query.part === "comparison" ? "comparison" : "lines", filters: lineFilters(query),
    page: invoicePage(query.invoice, query), comparison: query.invoice === sampleNumber ? { data: sampleComparison, error: null }
      : { data: { ...sampleComparison, invoiceNumber: query.invoice, result: "cannotCheck", customers: [] }, error: null },
    sync: null, invoices: { data: null, error: null }, fixture: { lines: matching(query.invoice, lineFilters(query)), retry: query.state === "retry", replaced: query.state === "replaced" }, ...common }
  const base = { sync: syncFixture(query.state), invoices: query.state === "listError" ? { data: null, error: "Unavailable" } : { data: list, error: null }, ...common }
  if (query.view === "history") {
    const customer = query.state === "nocustomer" ? null : customers[0]
    return { view: "history", customer: customer && { id: customer.id, name: customer.name }, invalid: chosenMonths(query, today).invalid,
      history: !customer ? { data: null, error: null } : query.state === "error" ? { data: null, error: "Unavailable" } : { data: historyFixture(query), error: null }, ...base }
  }
  if (query.view !== "unusual") return { view: "invoices", ...base }
  const monthsClosed = closedMonths(list, new Date("2026-12-30T09:00:00Z"))
  const month = validMonth(query.month) && monthsClosed.includes(query.month) ? query.month : monthsClosed[0] ?? null
  return { view: "unusual", months: monthsClosed, month, unusual: { data: month ? unusualFixture(month, query.state) : null, error: null }, ...base }
}
