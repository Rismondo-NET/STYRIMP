import { headers } from "next/headers"
import { everyCustomer, requestedCustomer, selectCustomer } from "@/lib/customer-selection"
import { loadMe } from "@/lib/internal-api"
import { loadOptionalJson } from "@/lib/overview-loader"
import type { CustomerListItem } from "@/types/customers"
import type { MeResponse } from "@/types/modules"

export async function partnerSelection<T extends { id: string }>(me: MeResponse, customers: T[] | null, requested?: string | string[]) {
  const requestedId = requestedCustomer(me.userId, requested, (await headers()).get("cookie") ?? "")
  const selection = selectCustomer(customers, requestedId)
  return { ...selection, requestedId, unavailableId: selection.customer ? undefined : requestedId }
}

/** Resolve the same customer for the shell and page before loading scoped data. */
export async function loadPartnerScope(requestedCustomerId?: string | string[]) {
  const [me, customers] = await Promise.all([
    loadMe(),
    loadOptionalJson<CustomerListItem[]>("/api/admin/customers"),
  ])
  return { me, customers: customers.data ?? [], ...await partnerSelection(me, customers.data, requestedCustomerId) }
}

// Global pages can keep a selection without making the first customer the current one.
export type PartnerPageProps = { searchParams: Promise<{ customerId?: string | string[] }> }

export async function loadPartnerShell({ searchParams }: PartnerPageProps, { allCustomers = false } = {}) {
  const requested = (await searchParams).customerId
  const { me, customers, customer, requestedId, unavailableId, problem } = await loadPartnerScope(requested)
  if (allCustomers && requested === everyCustomer) return { me, customers, customerId: undefined, unavailableId: undefined, customersUnavailable: problem === "failed" }
  return { me, customers, customerId: requestedId ? customer?.id : undefined, unavailableId, customersUnavailable: problem === "failed" }
}
