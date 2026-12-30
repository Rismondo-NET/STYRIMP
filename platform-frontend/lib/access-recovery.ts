import { moduleLabels, type ModuleKey } from "./customers.ts"
import { CUSTOMER_ROLES } from "./roles.ts"

export function serviceTitle(key: string) {
  const name = key.toLowerCase()
  return Object.hasOwn(moduleLabels, name) ? moduleLabels[name as ModuleKey] : key
}

export function roleTitle(role: string | null) {
  if (!role) return "No role"
  return Object.hasOwn(CUSTOMER_ROLES, role) ? CUSTOMER_ROLES[role as keyof typeof CUSTOMER_ROLES] : role
}

export const statusTitle = (status: string) => status === "active" ? "Active" : status === "suspended" ? "Suspended" : status

type Account = { id: string; displayName: string | null; email: string | null }
type Person = Account & { mayRequestChanges?: boolean; tenantId: string; objectId: string; status: string; role: string | null; guestBlocked: boolean; guestKey: string | null; guestHomeTenant: string | null; userId: string | null }
type Guest = Account & { entraOid: string; homeTenantId: string; suspendedAt?: string | null }
export type RecoveryCustomer = {
  id: string; name: string; tenantId: string; status: string; portalSignInEnabled: boolean
  allowedModules: string[]; disabledModules: string[]; people: Person[]; guests: Guest[]; fingerprint: string
}
export type Recovery = {
  state: "held" | "none" | "waiting"; since: string | null; reason: string | null; recordApplied: boolean
  needsCheck: boolean; unmatched: string[]; total: number; customers: RecoveryCustomer[]; revision: string
}

export function recoveryActions(data: Recovery, reviewed: string[]) {
  const held = data.state === "held" && !data.needsCheck
  const individual = held && data.customers.length > 0
  const bulk = held && data.recordApplied && !data.unmatched.length
  const count = data.customers.filter(c => reviewed.includes(c.fingerprint)).length
  return { individual, bulk, count, openAll: bulk && count === data.customers.length }
}

/** Entries name the tenant in the access record. After an ID conflict only the customer ID still fits. */
export function concerns(entry: string, customer: Pick<RecoveryCustomer, "id" | "tenantId">) {
  const text = entry.toLowerCase()
  return text.startsWith(customer.tenantId.toLowerCase() + " ") ||
    / customer (absent from record )?/.test(text) && text.endsWith(" " + customer.id.toLowerCase())
}
