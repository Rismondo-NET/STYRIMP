import { formatDate, formatDateTime } from "./datetime.ts"

export type Settings = { market: string; currency: string; markupPercent: number | null; azureMarkupPercent?: number | null; countries: Record<string, string>; month: string }
export type Customer = {
  id: string; name: string; enabled: boolean; showPrices: boolean; licensesCommerceMode?: string; market: string | null; markupPercent: number | null
  azureMarkupPercent?: number | null; effectiveAzureMarkup?: number | null; azureEnabled?: boolean
  effectiveMarket: string; effectiveCurrency: string; effectiveMarkup: number | null
}
export type Upload = { id: string; fileName: string; uploadedAt: string; market: string; month: string; rowCount: number; status: string; active: boolean; userErrorReason: string | null }
export type Lists = {
  month: string; asOf: string; uploads: Upload[]
  countries: { market: string; needed: string[]; available: string[]; current: boolean; list: Upload | null }[]
}
export type Line = {
  id: string; name: string; quantity: number | null; billingCycle: string; currency: string; termEnd: string | null; noEndDate?: boolean
  autoRenew: boolean | null; unitPrice: number | null; total: number | null
}
export type AdminLine = {
  subscription: Line; daysToRenewal: number | null
  pricing: { cost: number; markupPercent: number | null; erpPrice: number | null; aboveErp: boolean } | null
}
export type Estimate<T = Line> = { asOf: string; subscriptionsReadAt?: string | null; lastSyncStatus?: string | null; listMonth: string | null; subscriptions: T[]; totals: { currency: string; billingCycle: string; amount: number }[] }

export const billing = "/api/v1/admin/billing"
export const count = (value: number) => value.toLocaleString("de-AT")
export const percent = (value: number | null) => value === null ? "Not set" : `${count(value)} %`
export const money = (value: number, currency: string) => value.toLocaleString("de-AT", { style: "currency", currency, minimumFractionDigits: 2, maximumFractionDigits: 2 })
export const date = (value: string, time: boolean | "seconds" = false) => time === "seconds"
  ? `${formatDateTime(value)}:${String(new Date(value).getSeconds()).padStart(2, "0")}`
  : time ? formatDateTime(value) : formatDate(value)

export function estimateStatus(estimate: Pick<Estimate, "subscriptionsReadAt" | "lastSyncStatus">) {
  const { subscriptionsReadAt, lastSyncStatus } = estimate
  const failed = lastSyncStatus === "failed" || lastSyncStatus === "error"
  if (!subscriptionsReadAt) return failed ? "The subscription sync failed. No successful sync yet."
    : subscriptionsReadAt === null ? "Subscriptions have never been synced." : "Subscription sync time unavailable."
  const read = `Subscriptions last read ${formatDateTime(subscriptionsReadAt)}`
  return failed ? `The latest sync failed. ${read}. The estimate may be out of date.` : read
}

/** Countries and currencies without a list for the current month, as text. */
export const missingLists = (lists: Lists) => lists.countries.flatMap(({ market, current, needed, available }) => {
  const missing = needed.filter(currency => !current || !available.includes(currency))
  return missing.length ? [`${market} (${missing.join(", ")})`] : []
}).join(", ")

export const month = (value: string) => `${value.slice(5, 7)}.${value.slice(0, 4)}`
export const cycle = (value: string) => value === "ANNUAL" ? "Annual" : value === "MONTHLY" ? "Monthly" : value || "Unknown"

export type OfferSelection = { product: string; quantity: number }
export type OfferPrices = { currency: string; items: { product: string; quantity?: number; unitPrice: number | null }[] }

export const validQuantity = (quantity: number) => Number.isInteger(quantity) && quantity > 0 && quantity <= 2147483647

export function offerPricePath(customerId: string | null | undefined, products: readonly (string | OfferSelection)[]) {
  if (!customerId) return null
  const pairs = new Map<string, OfferSelection>()
  for (const value of products) {
    const pair = typeof value === "string" ? { product: value, quantity: 1 } : value
    if (validQuantity(pair.quantity)) pairs.set(`${pair.product}:${pair.quantity}`, pair)
  }
  if (!pairs.size) return null
  const query = new URLSearchParams()
  const explicit = products.some(value => typeof value !== "string")
  for (const { product, quantity } of pairs.values()) {
    query.append("product", product)
    if (explicit) query.append("quantity", String(quantity))
  }
  return `/api/v1/customers/${encodeURIComponent(customerId)}/billing/prices?${query}`
}

// The API prices up to 100 products per request.
function pricePages(path: string) {
  const [route, query] = path.split("?")
  const pairs = Array.from(new URLSearchParams(query))
  const products = pairs.filter(([key]) => key === "product")
  const quantities = pairs.filter(([key]) => key === "quantity")
  if (products.length <= 100) return [path]
  return Array.from({ length: Math.ceil(products.length / 100) }, (_, page) => {
    const slice = (items: string[][]) => items.slice(page * 100, page * 100 + 100)
    return `${route}?${new URLSearchParams([...slice(products), ...slice(quantities)])}`
  })
}

export type Quote = { path: string; prices: OfferPrices | null }

/** Prices of a page of offers. An answer for another selection, order, quantity or customer does not count. */
export function currentPrices(quote: Quote | undefined, path: string | null) {
  return path && quote?.path === path ? quote.prices : undefined
}

export function schedulePrices(path: string, receive: (prices: OfferPrices | null) => void, send = fetch) {
  const controller = new AbortController()
  const timer = setTimeout(async () => {
    let prices: OfferPrices | null = null
    try {
      const parts = await Promise.all(pricePages(path).map(async page => {
        const response = await send(page, { cache: "no-store", signal: controller.signal })
        return response.ok ? await response.json() as OfferPrices : null
      }))
      const [first] = parts
      // A partial answer or a mix of currencies would show a wrong total.
      if (first && parts.every(part => part && part.currency === first.currency))
        prices = { ...first, items: parts.flatMap(part => part?.items ?? []) }
    } catch {
      // Only a current request may show a price or a failure.
    }
    if (!controller.signal.aborted) receive(prices)
  }, 250)
  return () => { clearTimeout(timer); controller.abort() }
}

function unitPrice(prices: OfferPrices, product: string, quantity: number) {
  // A legacy response without quantities is only a quote for a single license.
  return prices.items.find(item => item.product === product && (item.quantity ?? 1) === quantity)?.unitPrice
}

export function offerPriceLabel(prices: OfferPrices | null, product: string, quantity = 1) {
  if (!prices) return "Price unavailable"
  const price = unitPrice(prices, product, quantity)
  if (price == null) return "Price on request"
  return `${money(price, prices.currency)} per license and ${offerPeriod(product)}`
}

function offerPeriod(product: string) {
  const plan = product.split(":")[3]?.toUpperCase()
  return plan === "ANNUAL" ? "year" : plan === "TRIENNIAL" ? "3 years" : "month"
}

export type RecurringPrice = { currency: string; period: string; amount: number } | null

export function offerAmount(prices: OfferPrices, { product, quantity }: OfferSelection): RecurringPrice {
  const price = unitPrice(prices, product, quantity)
  return price == null ? null : { currency: prices.currency, period: offerPeriod(product), amount: price * quantity }
}

/** Add only like currencies and periods. A known zero still belongs in the total. */
export function recurringTotals(lines: readonly RecurringPrice[]) {
  const amounts = new Map<string, Map<string, number>>()
  let unpriced = 0
  for (const line of lines) {
    if (!line) { unpriced++; continue }
    const group = amounts.get(line.currency) ?? new Map<string, number>()
    group.set(line.period, (group.get(line.period) ?? 0) + Math.round(line.amount * 100))
    amounts.set(line.currency, group)
  }
  return { unpriced, totals: Array.from(amounts).flatMap(([currency, group]) =>
    ["month", "year", "3 years"].filter(period => group.has(period))
      .map(period => `${money(group.get(period)! / 100, currency)} per ${period}`)) }
}

export function offerTotals(prices: OfferPrices, lines: readonly OfferSelection[]) {
  return recurringTotals(lines.filter(line => validQuantity(line.quantity)).map(line => offerAmount(prices, line)))
}

export function parseMarkup(text: string) {
  if (!text.trim()) return null
  if (!/^\d{1,4}([.,]\d{1,2})?$/.test(text.trim()) || Number(text.replace(",", ".")) > 1000)
    throw new Error("Enter 0 to 1000 percent with up to two decimal places.")
  return Number(text.replace(",", "."))
}

export async function request<T>(path: string, body?: object, signal?: AbortSignal): Promise<T> {
  const response = await fetch(billing + path, {
    signal,
    cache: "no-store",
    ...(body instanceof File ? { method: "POST", body, headers: { "X-File-Name": encodeURIComponent(body.name), "Content-Type": "application/octet-stream" } } :
      body ? { method: "POST", body: JSON.stringify(body), headers: { "Content-Type": "application/json" } } : {}),
  })
  const data = await response.json().catch(() => null)
  if (!response.ok || !data)
    throw Object.assign(new Error(data?.message || "Billing data could not be loaded. Please try again."), { status: response.status })
  return data
}
