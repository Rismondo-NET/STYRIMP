import type { CustomerListItem } from "../types/customers"
import { Busy, busyUntil } from "./retry-wait.ts"

export async function registerTenant(request: typeof fetch, form: {
  tenantId: string; name: string; licenseBilling?: boolean; azureBilling?: boolean
}): Promise<CustomerListItem> {
  const response = await request("/api/admin/customers", {
    method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(form),
  }).catch(() => null)
  const result = await response?.json().catch(() => null)
  const until = response && busyUntil(response, Date.now())
  if (until && result?.message) throw new Busy(result.message, until)
  if (!response?.ok || !result?.id) throw new Error(result?.message || "Could not confirm the new customer. Check Customers before trying again.")
  return result
}
