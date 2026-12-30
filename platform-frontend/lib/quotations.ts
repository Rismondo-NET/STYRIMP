import type { EstimateItem, Option } from "./estimate-pdf.ts"

export const quotationNotice = "Non-binding. Accepting does not place an order. Microsoft's prices at the time of ordering apply."
export const quotationStates = { draft: "Draft", sent: "Sent", accepted: "Accepted", declined: "Declined", withdrawn: "Withdrawn", superseded: "Superseded", expired: "Expired" }
export type Quotation = {
  id: string; label: string; number: number; version: number; currency: string; status: Exclude<keyof typeof quotationStates, "expired">
  createdAt: string; sentAt: string | null; updatedAt: string; answeredAt: string | null; convertedAt: string | null
  expired: boolean; replaced: boolean; validUntil: string; priceListMonth: string; note: string | null; answerNote: string | null
  items: { item: EstimateItem; name: string; unitPrice: string; total: string; requestId: string | null }[]
  totals: { billingCycle: string; amount: string }[]
}

export function quotationState(q: Quotation) {
  return q.expired && !q.convertedAt && ["sent", "accepted", "declined"].includes(q.status) ? "expired" : q.status
}

export function quotationAmount(value: string, currency: string) {
  const [whole, fraction = ""] = value.split(".")
  return whole.replace(/\B(?=(\d{3})+(?!\d))/g, " ") + "," + fraction.padEnd(2, "0") + " " + currency
}

const limited = /^\/api\/v1\/(?:admin\/)?customers\/[^/]+\/quotations(?:\/[^/]+\/([^/]+))?\/?$/i

/** The largest body the API accepts for this address, or 0 when it is no quotation. */
export function quotationLimit(pathname: string) {
  const match = limited.exec(pathname)
  if (!match) return 0
  return !match[1] || match[1].toLowerCase() === "edit" ? 128 * 1024 : 8192
}

export function quotationPath(customerId: string, staff: boolean) {
  return "/api/v1/" + (staff ? "admin/" : "") + "customers/" + encodeURIComponent(customerId) + "/quotations"
}

export async function postQuotation(path: string, body: unknown): Promise<Quotation> {
  const response = await fetch(path, { method: "POST", cache: "no-store", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body) })
  if (!response.ok) {
    const data = await response.json().catch(() => null)
    throw new Error(data?.message || "The quotation could not be saved. Reload the page and check its status.")
  }
  return response.json()
}

export function quotationInput(lines: Option[], validDays: number, note: string, currency: string) {
  return { items: lines.map(({ item }) => item), validDays, note, currency }
}
