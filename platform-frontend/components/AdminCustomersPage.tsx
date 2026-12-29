"use client"

import { useEffect, useRef, useState } from "react"
import { useRouter } from "next/navigation"
import CustomerInventory from "./CustomerInventory"
import type { Customer as Pricing } from "@/lib/billing"
import { moduleLabels, switchModule } from "@/lib/customers"
import { buildLinks } from "@/lib/navigation"
import { Plus, X } from "lucide-react"
import { Button } from "@/components/ui/button"
import type { CustomerListItem } from "@/types/customers"

type CreateFormState = {
  name: string
  tenantId: string
  licenseBilling?: boolean
  azureBilling?: boolean
}

type Props = {
  userId: string
  customerId?: string
  customers: CustomerListItem[]
  /** Null when prices could not be read. */
  pricing: Pricing[] | null
  customersUnavailable?: boolean
  request?: typeof fetch
  preview?: boolean
}

async function readJson<T>(response: Response): Promise<T | null> {
  return response.json().catch(() => null)
}

/** Every customer at a glance. Everything about one of them is on its own page. */
export default function AdminCustomersPage({ userId, customerId, customers, pricing, customersUnavailable, request = fetch, preview }: Props) {
  const router = useRouter()
  const [access, setAccess] = useState<Record<string, string[]>>({})
  const [changing, setChanging] = useState(false)
  const [problem, setProblem] = useState("")
  const [verified, setVerified] = useState(false)
  const [form, setForm] = useState<CreateFormState>({ name: "", tenantId: "" })
  const [isSaving, setIsSaving] = useState(false)
  const [isCreateOpen, setIsCreateOpen] = useState(false)
  const [createError, setCreateError] = useState<string | null>(null)
  const createDialogRef = useRef<HTMLDialogElement>(null)
  const address = (customerId: string) => buildLinks({ variant: "admin", roles: [], customerId, preview }).customer

  async function sendRequest(input: string, init?: RequestInit) {
    try {
      return await request(input, init)
    } catch {
      return Response.json({ message: "Could not reach STYRIMP. Check your connection and try again." }, { status: 503 })
    }
  }

  useEffect(() => {
    const dialog = createDialogRef.current
    if (isCreateOpen) dialog?.showModal()
    else dialog?.close()
  }, [isCreateOpen])

  async function handleCreateCustomer(event: React.FormEvent<HTMLFormElement>) {
    event.preventDefault()
    setIsSaving(true)
    setCreateError(null)

    if (!verified) {
      const response = await sendRequest("/api/v1/admin/customers/verify", {
        method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ tenantId: form.tenantId }),
      })
      const result = await readJson<{ name?: string | null; message?: string }>(response)
      if (!response.ok || !result) setCreateError(result?.message || "Could not verify the tenant. Check the ID and try again.")
      else {
        setForm({ ...form, name: result.name?.trim() || "" })
        setVerified(true)
      }
      setIsSaving(false)
      return
    }

    const response = await sendRequest("/api/admin/customers", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(form),
    })

    const payload = await readJson<CustomerListItem | { message?: string }>(response)

    if (!response.ok || !payload || !("id" in payload)) {
      setCreateError((payload as { message?: string } | null)?.message || "Could not create customer. Check the tenant details and try again.")
      setIsSaving(false)
      return
    }

    const customer = payload as CustomerListItem
    // The new customer opens at once, because access and prices still have to be set.
    window.location.assign(address(customer.id))
  }

  async function toggleBilling(customer: CustomerListItem, key: "costs" | "azure-costs", on: boolean) {
    setChanging(true)
    setProblem("")
    const originalAllowedModules = access[customer.id] ?? customer.allowedModules
    const allowedModules = switchModule(originalAllowedModules, key, on)
    const result = await sendRequest(`/api/admin/customers/${customer.id}/modules`, {
      method: "PATCH", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ allowedModules, originalAllowedModules }),
    })
    const saved = await readJson<CustomerListItem>(result)
    if (result.ok && saved?.allowedModules) setAccess({ ...access, [customer.id]: saved.allowedModules })
    else setProblem(`Could not confirm portal access for ${customer.name}. Reload the page before trying again.`)
    setChanging(false)
  }

  return <div className="portal-page-stack customers-page">
    <header className="autopilot-page-header">
      <div><h1 className="page-heading">Customers</h1>
        <p className="autopilot-stats"><span>{customersUnavailable ? "Customers unavailable" : `${customers.length} ${customers.length === 1 ? "customer" : "customers"}`}</span></p>
      </div>
      <div className="autopilot-page-actions">
        <a className="ui-button ui-button-outline ui-button-size-default" href={preview ? "/preview/customers/partner-center" : "/admin/customers/partner-center"}>Partner Center customers</a>
        <Button type="button" onClick={() => { setCreateError(null); setIsCreateOpen(true) }}><Plus className="ui-inline-icon" aria-hidden="true" />Add customer</Button>
      </div>
    </header>

    {customersUnavailable ? <div className="notice-banner notice-banner-error" role="alert">
      <p className="notice-title">Could not load customers</p>
      <Button variant="outline" onClick={() => router.refresh()}>Retry loading</Button>
    </div> : null}

    {problem && <p className="notice-banner notice-banner-error" role="alert">{problem}</p>}
    {customers.length ? <CustomerInventory key={JSON.stringify([userId, customerId])} userId={userId} customers={customers}
      pricing={pricing} access={access} address={address} changing={changing} problem={problem} toggleBilling={toggleBilling} />
      : customersUnavailable ? null : <div className="empty-panel" role="status">No customers yet. Add a customer tenant to manage portal access, prices and devices.</div>}

    <dialog ref={createDialogRef} className="modal-card customer-create-dialog" aria-labelledby="customer-create-title" aria-describedby="customer-create-description"
      onKeyDown={(event) => {
        if (event.key !== "Tab") return
        const controls = Array.from(event.currentTarget.querySelectorAll<HTMLElement>("button:not(:disabled), input:not(:disabled)"))
        const first = controls[0]
        const last = controls[controls.length - 1]
        if (!first) { event.preventDefault(); event.currentTarget.focus(); return }
        if (event.shiftKey && document.activeElement === first) { event.preventDefault(); last?.focus() }
        else if (!event.shiftKey && document.activeElement === last) { event.preventDefault(); first?.focus() }
      }}
      onCancel={(event) => { event.preventDefault(); if (!isSaving) setIsCreateOpen(false) }}>
      <div className="modal-header"><div><h2 id="customer-create-title" className="customers-section-title">Add customer</h2>
        <p id="customer-create-description" className="modal-description">Register a tenant to manage customer access and devices.</p></div>
        <button type="button" className="modal-close" aria-label="Close" disabled={isSaving} onClick={() => setIsCreateOpen(false)}><X aria-hidden="true" /></button></div>
      <form onSubmit={handleCreateCustomer}>
        <fieldset className="modal-content customers-create-fields" disabled={isSaving}>
          <div><label className="field-label" htmlFor="customer-tenant-id">Tenant ID</label><input id="customer-tenant-id" className="ui-input detail-mono" autoFocus required value={form.tenantId}
            onChange={(event) => { setVerified(false); setCreateError(null); setForm({ tenantId: event.target.value, name: "" }) }} placeholder="Tenant ID" aria-describedby="customer-tenant-helper" />
            <p id="customer-tenant-helper" className="field-helper-text">Use the Microsoft Entra tenant ID. STYRIMP verifies it through Partner Center.</p></div>
          {verified && <div><label className="field-label" htmlFor="customer-name">Customer name</label><input id="customer-name" className="ui-input" required value={form.name}
            onChange={(event) => setForm({ ...form, name: event.target.value })} placeholder="Customer name" aria-describedby="customer-name-helper" />
            <p id="customer-name-helper" className="field-helper-text">You can edit this name. A later sign-in check replaces it if Partner Center returns a name.</p></div>}
          {verified && (["licenseBilling", "azureBilling"] as const).map(key => <label key={key} className="customers-toggle-row">
            {moduleLabels[key === "licenseBilling" ? "costs" : "azure-costs"]}
            <input className="customers-switch" type="checkbox" role="switch" checked={!!form[key]}
              onChange={event => setForm({ ...form, [key]: event.target.checked })} />
          </label>)}
          {createError ? <p className="field-error-text" role="alert">{createError}</p> : null}
        </fieldset>
        <div className="modal-footer"><Button type="button" variant="outline" disabled={isSaving} onClick={() => setIsCreateOpen(false)}>Cancel</Button>
          <Button type="submit" disabled={isSaving}>{verified ? isSaving ? "Creating customer..." : "Create customer" : isSaving ? "Verifying tenant..." : "Verify tenant"}</Button></div>
      </form>
    </dialog>
  </div>
}
