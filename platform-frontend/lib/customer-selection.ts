/** Why a partner page has no customer to show. */
export type CustomerProblem = "failed" | "empty" | "unknown"

export type CustomerSelection<T> = { customer: T; problem: null } | { customer: null; problem: CustomerProblem }

/**
 * The one rule for the customer a partner page works on. Only a page opened without a customer falls back to the
 * first one. A customer that was asked for and is not there is never replaced by another.
 */
export function selectCustomer<T extends { id: string }>(customers: readonly T[] | null, requested?: string | string[] | null): CustomerSelection<T> {
  if (!customers) return { customer: null, problem: "failed" }
  if (!customers.length) return { customer: null, problem: "empty" }
  if (!requested) return { customer: customers[0], problem: null }
  const customer = customers.find((item) => item.id.toLowerCase() === String(requested).toLowerCase())
  return customer ? { customer, problem: null } : { customer: null, problem: "unknown" }
}

// A session cookie lets the server resolve the selection before it loads any scoped data.
// The local user ID is unique across tenants. The cookie never grants access.
export const customerCookie = (userId: string) => "styrimp-customer-" + encodeURIComponent(userId)

/** Pages that list work across customers accept this in the address in place of a customer. */
export const everyCustomer = "all"

export function requestedCustomer(userId: string, requested: string | string[] | undefined, cookies: string) {
  if (requested !== undefined) return typeof requested === "string" && requested ? requested : "invalid"
  const prefix = customerCookie(userId) + "="
  const value = cookies.split(";").map(part => part.trim()).find(part => part.startsWith(prefix))?.slice(prefix.length)
  return value === "" ? "invalid" : value
}

/** An empty selection may mean the requested tenant disappeared, even when others exist. */
export function selectPartnerCustomer<T extends { id: string }>(data: { customer: T | null; hasCustomers: boolean } | null,
  requested?: string): CustomerSelection<T> {
  if (!data) return { customer: null, problem: "failed" }
  if (!data.hasCustomers) return { customer: null, problem: "empty" }
  if (!data.customer) return { customer: null, problem: "unknown" }
  return selectCustomer([data.customer], requested)
}
