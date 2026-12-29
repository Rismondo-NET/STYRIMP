import type { CertificateCredential } from "./certificate"

export type ApiCustomer = { id: string; name: string; tenantId: string }

export const customerPermissions = [
  ["customers:read", "List customers"],
  ["devices:read", "Read devices"],
  ["subscriptions:read", "Read subscriptions"],
  ["requests:read", "Read requests"],
  ["billing:read", "Read billing estimates"],
  ["activity:read", "Read activity"],
] as const

export const permissionGroups = [
  ["Customers and services", customerPermissions],
  ["Platform", [["platform:read", "Read version and available update"]]],
  ["Console certificate", [["read", "Read certificate and deployments"], ["write", "Replace certificate"]]],
] as const

export function hasCustomerAccess(actions: string[]) {
  return customerPermissions.some(([action]) => actions.includes(action))
}

export function credentialPermissions(permissions: string[], selected: boolean, ids: string[]) {
  const actions = permissions.filter(action => action !== "read" && action !== "write")
  const customerIds = selected && hasCustomerAccess(actions) ? ids : null
  if (!permissions.length || customerIds?.length === 0) return null
  return { actions, customerIds, canRead: permissions.includes("read"), canWrite: permissions.includes("write") }
}

export function permissionLabels(row: CertificateCredential) {
  const grants = [...row.actions, ...(row.canRead ? ["read"] : []), ...(row.canWrite ? ["write"] : [])]
  return permissionGroups.flatMap(([, group]) => group.filter(([action]) => grants.includes(action)).map(([, label]) => label))
}

export function customerLabels(row: CertificateCredential, customers: ApiCustomer[] | null) {
  if (!hasCustomerAccess(row.actions)) return null
  if (row.customerIds === null) return "All customers"
  if (!customers) return "Customer names unavailable"
  // Two customers can share a display name. Only the tenant ID tells them apart.
  const shared = (name: string) => customers.filter(c => c.name.toLowerCase() === name.toLowerCase()).length > 1
  const names = new Map(customers.map(c => [c.id, shared(c.name) ? `${c.name} (${c.tenantId})` : c.name]))
  return row.customerIds.map(id => names.get(id) ?? "Deleted customer").join(", ")
}

export function matchingCustomers(customers: ApiCustomer[], search: string) {
  const text = search.trim().toLowerCase()
  return customers.filter(c => c.name.toLowerCase().includes(text) || c.tenantId.toLowerCase().includes(text))
}
