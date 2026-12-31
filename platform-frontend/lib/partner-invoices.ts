import { billing, money } from "./billing.ts"
import { parseDate } from "./datetime.ts"

/** Microsoft's invoices to the partner. Nothing here is an invoice to a customer. */
export const invoices = billing + "/partner-invoices"

export type Comparison = "match" | "difference" | "cannotCheck"
export type SyncState = "off" | "never" | "waiting" | "running" | "ok" | "failed"
export type InvoiceSync = {
  enabled: boolean; revision: number; state: SyncState; problem: string | null; message: string | null
  stage?: string | null; reason?: string | null; nextStep?: string | null; diagnostic?: string | null
  lastAttemptAt: string | null; lastSuccessAt: string | null; nextAttemptAt: string | null; pollAt: string | null; invoiceNumber: string | null
  /** Stored invoices that no longer or never matched the listed amount. */
  mismatches?: Mismatch[]
}
/** Amounts of a comparison are exact decimal text. A number would lose digits and could turn a difference into zero. */
export type Mismatch = {
  invoiceNumber: string; currency: string; invoiceDate: string; listedAmount: string | null; lineSum: string
  comparedSum: "total" | "subtotal"; difference: string | null
  /** The lines were verified before Microsoft's list changed, and are kept. */
  wasVerified: boolean
}
export type Invoice = {
  invoiceNumber: string; currency: string; invoiceDate: string; lineCount: number
  subtotal: number; tax: number; total: number; importedAt: string; complete: boolean; matchedAmount: "total" | "subtotal" | null
  /** The number of the copy that counts, when this row is a second spelling of it. */
  copyOf?: string | null
  /** Set only when the invoice is not verified because of the amount in Microsoft's list. */
  wasVerified?: boolean; listedAmount?: string | null; lineSum?: string | null; comparedSum?: "total" | "subtotal" | null; difference?: string | null
}
export type InvoiceLine = {
  invoiceNumber: string; lineNumber: number; tenantId: string; customerId: string | null; subscriptionId: string
  productId: string; skuId: string; productName: string; skuName: string; chargeType: string
  quantity: number | null; billableQuantity: number | null; effectiveUnitPrice: number | null
  subtotal: number; tax: number; total: number
  chargeStart: string | null; chargeEnd: string | null; subscriptionStart: string | null; subscriptionEnd: string | null
  term: string; billingFrequency: string; orderDate: string | null; creditReason: string
  pricingCurrency: string; exchangeRate: number | null; adjustment: string
}
export type InvoicePage = { invoice: Invoice; page: number; total: number; lines: InvoiceLine[] }
export type SubscriptionCheck = {
  subscriptionId: string; result: Comparison; billed: number | null; expected: number | null; delta: number | null
  tax: number | null; tolerance: number | null; reason: string
}
export type Reconciliation = {
  invoiceNumber: string; currency: string; result: Comparison; reason: string
  customers: { tenantId: string; result: Comparison; reason: string; subscriptions: SubscriptionCheck[] }[]
}
export type Alert = { current: number; median: number; delta: number; reason: string }
export type Contribution = { subscriptionId: string; productId: string; skuId: string; chargeType: string; delta: number }
export type ChangeLine = { invoiceNumber: string; lineNumber: number; chargeType: string; subtotal: number; subscriptionId: string; productId: string; skuId: string }
export type UnusualChange = {
  customerId: string; tenantId: string; currency: string; cost: Alert | null; seats: Alert | null
  baseline: string | null; contributions: Contribution[]; lines: ChangeLine[]
}
export type UnusualReport = { complete: boolean; reason: string; changes: UnusualChange[] }
/** Names of customers by customer id and by tenant id (lower case), for rows the API gives only identifiers for. */
export type Names = ReadonlyMap<string, string>

/** Microsoft's charge types in plain words, by lower-case value. Any other word is shown as Microsoft wrote it. */
const chargeLabels: Record<string, string> = {
  new: "New purchase", renew: "Renewal", cyclecharge: "Billing period charge", addquantity: "Quantity added",
  removequantity: "Quantity removed", movequantity: "Quantity moved", cancelimmediate: "Cancellation", convert: "Conversion",
  customercredit: "Credit to customer", extendterm: "Trial extended",
}
/** The spelling in Microsoft's documentation, which the filter sends when no line shows another one. */
const chargeSpelling = ["new", "renew", "cycleCharge", "addQuantity", "removeQuantity", "moveQuantity", "cancelImmediate", "convert", "customerCredit", "extendTerm"]
export const chargeLabel = (type: string) => chargeLabels[type.toLowerCase()] ?? type
/** Microsoft's own word, when the plain words differ from it. */
export const chargeWord = (type: string) => chargeLabel(type) === type ? "" : type

/** What the filter offers: every known type, and every other word on the lines read so far. Match the API case-insensitively while retaining the selected spelling. */
export function chargeOptions(seen: readonly string[], selected?: string) {
  const options = new Map<string, string>()
  for (const type of seen) options.set(type.toLowerCase(), type)
  for (const type of chargeSpelling) if (!options.has(type.toLowerCase())) options.set(type.toLowerCase(), type)
  if (selected) options.set(selected.toLowerCase(), selected)
  return [...options.values()].map(value => ({ value, label: chargeLabel(value) }))
    .sort((a, b) => a.label.localeCompare(b.label, "en"))
}

export const comparisonLabels: Record<Comparison, string> = { match: "Matches", difference: "Difference", cannotCheck: "Cannot be checked" }
export const comparisonBadges = { match: "success", difference: "info", cannotCheck: "neutral" } as const
export const syncLabels: Record<SyncState, string> = {
  off: "Off", never: "Waiting for first import", waiting: "Queued", running: "Importing", ok: "Up to date", failed: "Import failed",
}
const verified = "Checked against Microsoft's list"
const unverified = "Not verified"
/** A finished import with a stored mismatch is neither "Up to date" nor still waiting for the first import. */
export const syncLabel = ({ state, mismatches }: Pick<InvoiceSync, "state" | "mismatches">) =>
  mismatches?.length && (state === "ok" || state === "never") ? unverified : syncLabels[state]
export const extraCopy = "Extra copy"
export const extraCopyNote = (counted: string) =>
  `This is a second copy of invoice ${counted}, stored with another spelling of the number. It is not counted.`
export const invoiceState = ({ complete, copyOf }: Pick<Invoice, "complete" | "copyOf">) =>
  copyOf ? extraCopy : complete ? verified : unverified
/** Only a verified invoice that is not an extra copy looks like a success. */
export const invoiceVariant = ({ complete, copyOf }: Pick<Invoice, "complete" | "copyOf">) => complete && !copyOf ? "success" : "neutral"
/** What an invoice that is not verified says about the amount in Microsoft's list, otherwise null. */
export const mismatchOf = ({ complete, copyOf, wasVerified = false, listedAmount = null, lineSum, comparedSum, difference = null }: Invoice) => {
  if (complete || copyOf || lineSum == null || !wasVerified && (listedAmount == null || difference == null)) return null
  const sum = comparedSum === "subtotal" ? "before tax" : "with tax"
  return { wasVerified, listedAmount, lineSum, difference, sumLabel: wasVerified ? `Verified sum of the lines ${sum}` : `Sum of the lines ${sum}` }
}
/** A word joiner. Without it a long amount can wrap right after its sign. */
const joined = "\u2060"
/** An amount with every decimal place, so a tiny difference never reads as zero. */
export function exact(value: string, currency: string) {
  const [whole, fraction = ""] = value.replace("-", "").split(".")
  const format = new Intl.NumberFormat("de-AT", { style: "currency", currency, minimumFractionDigits: 2, maximumFractionDigits: 2 })
  const grouped = format.formatToParts(BigInt(whole)).filter(part => part.type === "integer" || part.type === "group")
    .map(part => part.value).join("")
  return format.formatToParts(value.startsWith("-") ? -1 : 1).map(part =>
    part.type === "integer" ? grouped : part.type === "fraction" ? fraction.padEnd(2, "0")
      : part.type === "minusSign" ? part.value + joined : part.value).join("")
}
export const exactSigned = (value: string, currency: string) =>
  (value.startsWith("-") || !/[1-9]/.test(value) ? "" : "+" + joined) + exact(value, currency)
export const storedNote = "The lines shown come from the first export STYRIMP stored, not necessarily the newest. Only an export that adds up replaces them."
export const keptNote = "Microsoft's list changed after these lines were verified. STYRIMP keeps them until a newer export adds up, and none has so far."
/** The line of one invoice in the notice above the list. */
export const mismatchNote = ({ wasVerified, difference, currency }: Pick<Mismatch, "wasVerified" | "difference" | "currency">) =>
  unverified.toLowerCase() + (difference == null ? "" : `, difference ${exactSigned(difference, currency)}`) + "." +
    (wasVerified ? " Microsoft's list changed after its lines were verified. The verified lines are kept." : "")
export const compareAdvice = "Compare it with Partner Center. STYRIMP checks it again automatically while the daily import is on."
export const noSubscription = "No subscription ID"
export const unknownCustomer = "Unknown customer"

const uuid = /^[a-f\d]{8}(-[a-f\d]{4}){3}-[a-f\d]{12}$/i
export const validNumber = (value: string) => /^[A-Za-z0-9][A-Za-z0-9_-]{0,79}$/.test(value)
export const validMonth = (value: string | undefined): value is string => !!value && /^\d{4}-(0[1-9]|1[0-2])-01$/.test(value)

export function nameIndex(customers: readonly { id: string; name: string; tenantId: string }[] | null | undefined): Names {
  return new Map((customers ?? []).flatMap(({ id, name, tenantId }) => [[id.toLowerCase(), name], [tenantId.toLowerCase(), name]]))
}

export function customerName(names: Names, customerId: string | null | undefined, tenantId?: string) {
  const name = (customerId ? names.get(customerId.toLowerCase()) : undefined) ?? (tenantId ? names.get(tenantId.toLowerCase()) : undefined)
  return name ?? (tenantId ? `${unknownCustomer} · ${tenantId.slice(0, 8)}` : unknownCustomer)
}

export const price = (value: number | null | undefined, currency: string) => value == null || !/^[a-z]{3}$/i.test(currency) ? "—"
  : value.toLocaleString("de-AT", { style: "currency", currency, minimumFractionDigits: 2, maximumFractionDigits: 4 })
export const amount = (value: number | null | undefined, currency: string) => value == null ? "—" : money(value, currency)
/** A difference always shows its direction. */
export const signed = (value: number | null | undefined, currency: string) =>
  value == null ? "—" : (value > 0 ? "+" : "") + money(value, currency)
export const quantity = (value: number | null | undefined) => value == null ? "—" : value.toLocaleString("de-AT", { maximumFractionDigits: 4 })
export const monthLabel = (value: string) => `${value.slice(5, 7)}.${value.slice(0, 4)}`

/** Closed months with at least one invoice, newest first. The API reads a month after it has ended. */
export function closedMonths(list: readonly Pick<Invoice, "invoiceDate">[], now = new Date()) {
  const current = now.toISOString().slice(0, 7) + "-01"
  const oldest = new Date(Date.UTC(now.getUTCFullYear(), now.getUTCMonth() - 23, 1)).toISOString().slice(0, 10)
  return [...new Set(list.map(({ invoiceDate }) => invoiceDate.slice(0, 7) + "-01"))]
    .filter(month => month < current && month >= oldest).sort().reverse()
}

/** What the address of the invoices tab may carry. */
export type InvoiceQuery = {
  customerId?: string | string[]; tab?: string; view?: string; month?: string; invoice?: string; part?: string
  from?: string; to?: string
  customer?: string; tenant?: string; subscription?: string; chargeType?: string
}
export type LineFilters = { customer?: string; tenant?: string; subscription?: string; chargeType?: string }

/** Reads what a page address may carry. Anything else is dropped, so a mistyped link shows all lines. */
export function lineFilters(query: { customer?: string; tenant?: string; subscription?: string; chargeType?: string }): LineFilters {
  const text = (value: string | undefined, max: number) => value && value.length <= max && !/[\u0000-\u001f]/.test(value) ? value : undefined
  return {
    customer: query.customer && uuid.test(query.customer) ? query.customer : undefined,
    tenant: query.tenant && uuid.test(query.tenant) ? query.tenant : undefined,
    subscription: text(query.subscription, 200), chargeType: text(query.chargeType?.trim(), 80),
  }
}

/** The filters in the names of the API, with a page after the first when one is asked for. */
export function apiFilters(filters: LineFilters, page = 1) {
  const query = new URLSearchParams()
  if (page > 1) query.set("page", String(page))
  if (filters.customer) query.set("customerId", filters.customer)
  if (filters.tenant) query.set("tenantId", filters.tenant)
  if (filters.subscription) query.set("subscriptionId", filters.subscription)
  if (filters.chargeType) query.set("chargeType", filters.chargeType)
  return query
}

/** An address in the console for one invoice. `kept` carries the customer that the console is scoped to. */
export function invoiceHref(number: string, part: "lines" | "comparison", filters: Partial<LineFilters> = {}, kept = "") {
  const query = new URLSearchParams(kept)
  query.set("tab", "invoices")
  query.set("invoice", number)
  if (part === "comparison") query.set("part", part)
  else {
    if (filters.customer) query.set("customer", filters.customer)
    if (filters.tenant) query.set("tenant", filters.tenant)
    if (filters.subscription) query.set("subscription", filters.subscription)
    if (filters.chargeType) query.set("chargeType", filters.chargeType)
  }
  return "?" + query
}

/** The address of the tab itself, with the customer scope kept and anything else added. */
export const tabHref = (kept: string, extra: Record<string, string> = {}) =>
  "?" + new URLSearchParams({ ...Object.fromEntries(new URLSearchParams(kept)), tab: "invoices", ...extra })

export const csvPath = (number: string, filters: LineFilters) => {
  const query = apiFilters(filters).toString()
  return `${invoices}/${encodeURIComponent(number)}/csv${query ? "?" + query : ""}`
}

/** An invoice date as people type it, DD.MM.YYYY, within the 24 months the API accepts. */
export function importDate(text: string, now = new Date()) {
  const iso = parseDate(text)
  if (!iso) return { error: "Enter the issue date as DD.MM.YYYY, for example 28.11.2026.", iso: undefined }
  const oldest = new Date(Date.UTC(now.getUTCFullYear(), now.getUTCMonth() - 23, 1)).toISOString().slice(0, 10)
  if (iso > now.toISOString().slice(0, 10) || iso < oldest)
    return { error: "STYRIMP keeps 24 months of invoices. Enter an issue date within the last 24 months.", iso: undefined }
  return { iso, error: undefined }
}

export function importRequest(number: string, dateText: string, revision: number, now = new Date()) {
  const invoiceNumber = number.trim()
  if (!validNumber(invoiceNumber))
    return { body: undefined, error: "Enter the invoice number as shown in Partner Center. It has letters, digits, hyphens or underscores and no spaces." }
  const date = importDate(dateText, now)
  return date.iso ? { body: { revision, invoiceNumber, invoiceDate: date.iso }, error: undefined } : { body: undefined, error: date.error }
}

/** Counts per result across all subscriptions of one comparison. */
export function comparisonCounts(report: Reconciliation) {
  const counts: Record<Comparison, number> = { match: 0, difference: 0, cannotCheck: 0 }
  for (const customer of report.customers) for (const subscription of customer.subscriptions) counts[subscription.result]++
  return counts
}

export type CheckRow = {
  id: string; tenantId: string; customer: string; customerResult: Comparison; customerReason: string; currency: string
} & SubscriptionCheck

export function checkRows(report: Reconciliation, names: Names): CheckRow[] {
  return report.customers.flatMap(customer => customer.subscriptions.map((subscription, index) => ({
    ...subscription, id: `${customer.tenantId}:${subscription.subscriptionId}:${index}`, tenantId: customer.tenantId,
    customer: customerName(names, null, customer.tenantId),
    customerResult: customer.result, customerReason: customer.reason, currency: report.currency,
  })))
}

export type ChangeRow = UnusualChange & { id: string; customer: string; what: string }

export function changeRows(report: UnusualReport, names: Names): ChangeRow[] {
  return report.changes.map(change => ({
    ...change, id: `${change.tenantId}:${change.currency}`, customer: customerName(names, change.customerId, change.tenantId),
    what: change.cost && change.seats ? "Cost and seats" : change.cost ? "Cost" : "Seats",
  }))
}
