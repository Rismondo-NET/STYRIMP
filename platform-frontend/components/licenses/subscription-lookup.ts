import type { LicenseSubscriptionSummaryItem as Item } from "../../types/customers"

export type SubscriptionSender = (path: string, init?: RequestInit) => Promise<Response>

// A saved cart can span many pages. Only a complete, successful lookup establishes absence.
export async function lookupSubscriptions(base: string, ids: string[], send: SubscriptionSender, signal: AbortSignal) {
  const result: Item[] = []
  const unique = [...new Set(ids)]
  for (let i = 0; i < unique.length; i += 50) {
    const query = new URLSearchParams()
    for (const id of unique.slice(i, i + 50)) query.append("id", id)
    const response = await send(base + "/lookup?" + query, { signal, cache: "no-store" })
    if (!response.ok) throw new Error()
    const rows = await response.json()
    if (!Array.isArray(rows) || rows.some(row => typeof row?.partnerCenterSubscriptionId !== "string")) throw new Error()
    result.push(...rows)
  }
  return result
}
