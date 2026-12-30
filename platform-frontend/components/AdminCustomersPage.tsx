"use client"

import { useRetryFocus } from "@/components/inventory/InventoryTable"
import { useEffect, useState } from "react"
import { useSearchParams } from "next/navigation"
import { AddCustomer } from "./PartnerCenterCustomers"
import CustomerInventory, { useCustomerPages, type Customer } from "./CustomerInventory"
import { switchModule } from "@/lib/customers"
import { buildLinks } from "@/lib/navigation"
import { Plus } from "lucide-react"
import { Button } from "@/components/ui/button"
import type { CustomerListItem } from "@/types/customers"

type Props = {
  userId: string
  customerId?: string
  request?: typeof fetch
  preview?: boolean
  onAdded?: (customer: CustomerListItem) => void
}

async function readJson<T>(response: Response): Promise<T | null> {
  return response.json().catch(() => null)
}

/** Every customer at a glance. Everything about one of them is on its own page. */
export default function AdminCustomersPage({ userId, customerId, request = fetch, preview, onAdded }: Props) {
  const list = useCustomerPages(request)
  const { customerCount, server } = list
  const { surface, anchor, retry } = useRetryFocus(server)
  const customersUnavailable = customerCount === undefined && !!server.failure
  const [access, setAccess] = useState<Record<string, string[]>>({})
  const [changes, setChanges] = useState<Record<string, "saving" | "failed" | "saved" | "stale">>({})
  const params = useSearchParams()
  const [isCreateOpen, setIsCreateOpen] = useState(params.get("add") === "1")
  // Going back later must not open the dialog again.
  useEffect(() => {
    const url = new URL(window.location.href)
    if (!url.searchParams.has("add")) return
    url.searchParams.delete("add")
    window.history.replaceState(null, "", url)
  }, [])
  const address = (customerId: string) => buildLinks({ variant: "admin", roles: [], customerId, preview }).customer

  async function sendRequest(input: string, init?: RequestInit) {
    try {
      return await request(input, init)
    } catch {
      return Response.json({ message: "Could not reach STYRIMP. Check your connection and try again." }, { status: 503 })
    }
  }

  async function toggleBilling(customer: Customer, key: "costs" | "azure-costs" | "invoices", on: boolean) {
    setChanges(previous => ({ ...previous, [customer.id]: "saving" }))
    const originalAllowedModules = access[customer.id] ?? customer.allowedModules
    const allowedModules = switchModule(originalAllowedModules, key, on)
    const result = await sendRequest(`/api/admin/customers/${customer.id}/modules`, {
      method: "PATCH", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ allowedModules, originalAllowedModules }),
    })
    const saved = await readJson<CustomerListItem>(result)
    if (result.ok && saved?.id === customer.id && saved.allowedModules) {
      setAccess(previous => ({ ...previous, [customer.id]: saved.allowedModules }))
      setChanges(previous => ({ ...previous, [customer.id]: "saved" }))
      void server.refresh()
    } else setChanges(previous => ({ ...previous, [customer.id]: result.status === 409 ? "stale" : "failed" }))
  }

  return <div ref={surface} className="portal-page-stack customers-page">
    <header className="autopilot-page-header">
      <div><h1 ref={anchor} tabIndex={-1} className="page-heading">Customers</h1>
        <p className="autopilot-stats"><span>{customersUnavailable ? "Customers unavailable" : customerCount === undefined ? "Loading customers..." : `${customerCount} ${customerCount === 1 ? "customer" : "customers"}`}</span></p>
      </div>
      <div className="autopilot-page-actions">
        <a className="summary-link" href={buildLinks({ variant: "admin", roles: [], preview }).accessRequests}>Access requests</a>
        <Button type="button" onClick={() => setIsCreateOpen(true)}><Plus className="ui-inline-icon" aria-hidden="true" />Add customer</Button>
      </div>
    </header>

    {customersUnavailable ? <div className="notice-banner notice-banner-error" role="alert">
      <p className="notice-title">Could not load customers</p>
      <Button variant="outline" onClick={() => retry()}>Retry loading</Button>
    </div> : null}

    {!customersUnavailable && customerCount !== 0 ? <CustomerInventory request={request} key={JSON.stringify([userId, customerId])} userId={userId} list={list}
      access={access} address={address} changes={changes} toggleBilling={toggleBilling} />
      : customersUnavailable ? null : <div className="empty-panel" role="status">No customers yet. Add a customer tenant to manage portal access, prices and devices.</div>}

    {isCreateOpen && <AddCustomer userId={userId} preview={preview} request={request} close={() => setIsCreateOpen(false)} onAdded={onAdded} />}
  </div>
}
