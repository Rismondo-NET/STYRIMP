export type SwitcherCustomer = {
  id: string
  name: string
  tenantId: string
  status: string
}

// What still makes sense for another customer. A request or a product of the first one does not.
const keptParams = ["tab", "view", "area", "result", "status", "type", "actor", "search", "from", "to", "variant", "customers", "state"]

/** The same page for another customer. The customer list leads to the page of the chosen one. */
export function switchedAddress(pathname: string, params: Pick<URLSearchParams, "get">, customerId: string) {
  const next = new URLSearchParams({ customerId })
  for (const key of keptParams) {
    const value = params.get(key)
    if (value) next.set(key, value)
  }
  return `${pathname.replace(/\/customers$/, "/customer")}?${next}`
}

/** The search field is offered while the number of customers is not known yet, and for more than six. */
export function customerSearchEnabled(total: number | undefined) {
  return total === undefined || total > 6
}

export function filterSwitcherCustomers(customers: readonly SwitcherCustomer[], query: string) {
  const search = query.trim().toLowerCase()
  return customers.filter((customer) => !search || customer.name.toLowerCase().includes(search) || customer.tenantId.toLowerCase().includes(search))
}
