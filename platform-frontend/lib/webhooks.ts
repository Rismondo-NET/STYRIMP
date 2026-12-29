/** Names can repeat or read like the scope for all. Then the tenant ID tells them apart. */
export function customerName(customers: { id: string; name: string; tenantId: string }[], id: string) {
  const customer = customers.find(c => c.id === id)
  if (!customer) return "Unknown customer"
  const plain = (name: string) => name.trim().toLowerCase()
  const same = customers.some(c => c.id !== id && plain(c.name) === plain(customer.name))
  return same || plain(customer.name) === "all customers" ? customer.name + " (" + customer.tenantId + ")" : customer.name
}
