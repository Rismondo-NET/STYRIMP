import { headers } from "next/headers"
import { everyCustomer, requestedCustomer, selectPartnerCustomer } from "@/lib/customer-selection"
import { loadMe } from "@/lib/internal-api"
import { loadOptionalJson } from "@/lib/overview-loader"
import type { CustomerListItem } from "@/types/customers"
import type { SwitcherCustomer } from "@/lib/customer-switcher"

const root = "/api/v1/admin/customers"
type Selection = { customer: CustomerListItem | null; hasCustomers: boolean }

/** Only settings with a complete multi-select or a tenant-ID lookup need the directory. */
export const loadDirectory = () => loadOptionalJson<SwitcherCustomer[]>(root + "/directory")

/** Global pages preserve a choice but do not select a default customer. */
export async function loadPartnerScope(requested?: string | string[], useDefault = true) {
  const me = await loadMe()
  const requestedId = requestedCustomer(me.userId, requested, (await headers()).get("cookie") ?? "")
  const id = requestedId && /^[a-f\d]{8}(-[a-f\d]{4}){3}-[a-f\d]{12}$/i.test(requestedId) ? requestedId : "none"
  const query = useDefault && !requestedId ? "" : "?customerId=" + id
  const { data } = await loadOptionalJson<Selection>(root + "/selection" + query)
  const selection = selectPartnerCustomer(data, requestedId)
  const customers = selection.customer ? [selection.customer] : []
  return { me, customers, hasCustomers: !!data?.hasCustomers, ...selection, requestedId, unavailableId: selection.customer ? undefined : requestedId }
}

export type PartnerPageProps = { searchParams: Promise<{ customerId?: string | string[] }> }

export async function loadPartnerShell({ searchParams }: PartnerPageProps, { allCustomers = false } = {}) {
  const requested = (await searchParams).customerId
  const { me, customers, hasCustomers, customer, unavailableId, problem } = await loadPartnerScope(requested, false)
  return { me, customers, hasCustomers, customerId: customer?.id,
    unavailableId: allCustomers && requested === everyCustomer ? undefined : unavailableId, customersUnavailable: problem === "failed" }
}
