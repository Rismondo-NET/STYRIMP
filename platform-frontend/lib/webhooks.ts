/** Names can repeat. Then only the tenant ID tells two customers apart. */
export function customerName(customers: { id: string; name: string; tenantId: string }[], id: string) {
  const customer = customers.find(c => c.id === id)
  if (!customer) return "Unknown customer"
  const same = customers.some(c => c.id !== id && c.name.trim().toLowerCase() === customer.name.trim().toLowerCase())
  return same ? customer.name + " (" + customer.tenantId + ")" : customer.name
}
