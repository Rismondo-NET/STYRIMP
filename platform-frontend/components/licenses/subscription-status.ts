export type SubscriptionFilter = "active" | "suspended" | "deleted" | "all"

export const DEFAULT_SUBSCRIPTION_FILTER: SubscriptionFilter = "active"

function normalize(status?: string | null) {
  return (status || "").trim().toLowerCase()
}

/** The sync sets this when Microsoft stops returning a subscription. What happened to it is not known. */
const NOT_RETURNED = "not_returned"

export function isDeletedStatus(status?: string | null) {
  return ["deleted", NOT_RETURNED].includes(normalize(status))
}

export function subscriptionStatusLabel(status?: string | null) {
  return normalize(status) === NOT_RETURNED ? "No longer listed" : status || "Unknown"
}

export function isHistoricalStatus(status?: string | null) {
  return /^(deleted|not_returned|expired|cancelled|canceled|ended|historical)(?:$|[_ -])/.test(normalize(status))
}

export function matchesSubscriptionStatus(status: string | null | undefined, filter: SubscriptionFilter = DEFAULT_SUBSCRIPTION_FILTER) {
  if (filter === "all") return true
  if (filter === "deleted") return isDeletedStatus(status)
  if (filter === "suspended") return normalize(status) === "suspended"
  return normalize(status) === "active"
}

/** Items billed by use have no seats, so the seat change is left out. The server decides which items these are. */
export function subscriptionChanges(status?: string | null, usageBased?: boolean): string[] {
  switch (normalize(status)) {
    case "active": return usageBased ? ["suspend", "cancel"] : ["change_quantity", "suspend", "cancel"]
    case "suspended": return ["reactivate"]
    default: return []
  }
}

export function exportPath(customerId: string, filter?: SubscriptionFilter, search?: string, renewal?: string) {
  const query = new URLSearchParams({ customerId })
  if (filter) query.set("status", filter)
  if (renewal) query.set("renewal", renewal)
  if (search?.trim()) query.set("search", search.trim())
  return `/api/v1/admin/licenses/export?${query}`
}
