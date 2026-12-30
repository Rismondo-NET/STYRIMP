"use client"

import type { CustomerListItem } from "@/types/customers"
import { registerTenant } from "@/lib/partner-center-page"
import { moduleLabels } from "@/lib/customers"
import { useServerPages, type ServerPage } from "./inventory/useServerPages"
import { useRetryWait } from "./useRetryWait"
import { Busy, busyUntil } from "@/lib/retry-wait"
import { Building2 } from "lucide-react"
import { useCallback, useEffect, useRef, useState } from "react"
import { CopyValue, Drawer, InventoryTable, useRetryFocus, type Column, type InventorySort } from "@/components/inventory/InventoryTable"
import { Button } from "@/components/ui/button"
import { Match, SearchField } from "@/components/ui/search"
import { Skeleton } from "@/components/ui/skeleton"
import { formatDateTime } from "@/lib/datetime"
import { buildLinks } from "@/lib/navigation"
import type { DiscoveredCustomer } from "@/lib/partner-center-customers"

type Row = DiscoveredCustomer & { id: string }
type Snapshot = ServerPage<Row> & { readAt: string; relationships: string[]; available: number }
type Props = { userId: string; preview?: boolean; request?: typeof fetch; onAdded?: (customer: CustomerListItem) => void }
const defaults = { keys: ["customer", "status", "relationship", "duplicate", "open"], widths: {}, height: 56 }
const guidance = "Adding a customer gives nobody portal access."
// Microsoft returns "reseller" or "microsoft_support".
const words = (value: string) => value.charAt(0).toUpperCase() + value.slice(1).replaceAll("_", " ")

function useDiscovery(request: typeof fetch, filters: Record<string, string>, enabled = true) {
  const wait = useRetryWait()
  const note = wait.note
  const snapshot = useRef<string>("")
  const expired = useRef(false)
  const send = useCallback(async (url: string, init?: RequestInit) => {
    if (snapshot.current) url += "&readAt=" + encodeURIComponent(snapshot.current)
    const response = await request(url, init).catch(() => Response.json({
      message: "Could not reach STYRIMP. Check your connection and try again.",
    }, { status: 503 }))
    if (response.status === 403) return Response.json({
      message: "You need partner administrator access to list customers. Check your account.",
    }, { status: 403 })
    if (!init?.signal?.aborted) expired.current = response.status === 410
    note(response)
    if (response.ok && !snapshot.current) {
      const first = await response.clone().json()
      if (!init?.signal?.aborted) snapshot.current = first.readAt
    }
    return response
  }, [request, note])
  const list = useServerPages<Row, Snapshot>("/api/v1/admin/customers/partner-center/page",
    new URLSearchParams(filters).toString(), send, { enabled, live: false })
  // Only an expired list is read from Partner Center again. Anything else repeats the failed page.
  const retry = () => {
    if (!expired.current) return void list.retry()
    snapshot.current = ""
    void list.refresh()
  }
  return { ...list, retry, waiting: wait.waiting, label: wait.label, error: list.failure && (list.message || "Could not load Partner Center customers.") }
}

export default function PartnerCenterCustomers({ userId, preview, request = fetch, onAdded }: Props) {
  const [search, setSearch] = useState("")
  const [view, setView] = useState("")
  const [status, setStatus] = useState("")
  const [relationship, setRelationship] = useState("")
  const [selected, setSelected] = useState<DiscoveredCustomer | null | undefined>()
  const [sort, setSort] = useState<InventorySort>()
  const list = useDiscovery(request, { search, view, status, relationship, sort: sort?.key ?? "", direction: sort?.descending ? "desc" : "asc" })
  const { page: data, error } = list
  // Keep the table with its search and filters while a page loads or fails.
  const [last, setLast] = useState<Snapshot>()
  if (list.denied && last) setLast(undefined)
  if (list.denied && selected !== undefined) setSelected(undefined)
  if (data && data !== last) setLast(data)
  const relationships = Object.fromEntries((last?.relationships ?? []).map(value => [value, words(value)]))
  const open = (row: DiscoveredCustomer) => row.customerId
    ? <a className="summary-link" href={buildLinks({ variant: "admin", roles: [], customerId: row.customerId, preview }).customer} aria-label={`Open customer ${row.name || row.tenantId}`}>Open customer</a>
    : <Button aria-label={`Select ${row.name || row.tenantId}`} onClick={() => setSelected(row)}>Select</Button>
  const columns: Column<DiscoveredCustomer>[] = [
    { key: "customer", label: "Customer", width: 280, min: 180, max: 600, text: row => row.name || row.tenantId },
    { key: "status", label: "STYRIMP", width: 150, min: 100, max: 300,
      text: row => row.status ? words(row.status) : "Not in STYRIMP" },
    { key: "relationship", label: "Relationship", width: 140, min: 110, max: 300, text: row => row.relationship && words(row.relationship) },
    { key: "duplicate", label: "Possible duplicate", width: 180, min: 130, max: 360, text: row => row.duplicateReason },
    { key: "open", label: "Action", width: 130, min: 110, max: 260, sortable: false, text: () => "", cell: open },
    { key: "tenant", label: "Tenant ID", width: 290, min: 140, max: 460, text: row => row.tenantId },
    { key: "domain", label: "Domain", width: 210, min: 130, max: 460, text: row => row.domain },
  ]
  return <div className="portal-page-stack customers-page">
    <header className="autopilot-page-header">
      <div><h1 className="page-heading">Partner Center customers</h1>
        {last && <p className="autopilot-stats">Read {formatDateTime(last.readAt)}. {guidance}</p>}
      </div>
      <a className="ui-button ui-button-outline ui-button-size-default" href={buildLinks({ variant: "admin", roles: [], preview }).customers}>Back to Customers</a>
    </header>
    <section><Button variant="outline" onClick={() => setSelected(null)}>Enter tenant ID manually</Button></section>
    {selected !== undefined && <AddCustomer initial={selected} userId={userId} preview={preview} request={request} close={() => setSelected(undefined)} onAdded={onAdded} />}
    {error && !last ? <div className="notice-banner notice-banner-error" role="alert">
      <p>{error}</p>
      <Button variant="outline" disabled={list.loading || list.waiting} onClick={list.retry}>{list.loading ? "Loading customers..." : list.waiting ? list.label : "Try again"}</Button>
    </div> : !last ? <div className="table-skeleton" role="status" aria-label="Loading Partner Center customers">
      {[1, 2, 3, 4].map(key => <Skeleton className="table-skeleton-row" key={key} />)}
    </div> : last.available === 0 ? <div className="empty-panel" role="status">Partner Center returned no customers. Check your customer relationships in Partner Center.</div>
      : <InventoryTable noun="customers" label="Partner Center customers" selectable={false}
        storageKey={`styrimp:inventory:partner-center-customers:${userId}`} rows={data?.items ?? []} total={data?.total ?? 0} columns={columns}
        server={{ ...list, nextCursor: data?.nextCursor ?? null }} order={{ sort: sort ?? { key: "customer", descending: false }, change: setSort }} defaults={defaults}
        category={{ label: "Customer registration", value: view, change: setView, initial: "", counts: last.counts,
          options: { "": "All", local: "In STYRIMP", other: "Not in STYRIMP", duplicates: "Possible duplicates" } }}
        filters={[
          { label: "STYRIMP status", value: status, change: setStatus, options: { "": "All statuses", active: "Active", suspended: "Suspended" } },
          { label: "Relationship", value: relationship, change: setRelationship, options: { "": "All relationships", ...relationships } },
        ]}
        search={search} placeholder="Name, domain or tenant ID" onSearch={value => setSearch(value.slice(0, 256))}
        clear={() => { setSearch(""); setView(""); setStatus(""); setRelationship("") }}
        identity={row => ({ icon: <Building2 size={22} aria-hidden="true" />, secondary: <Match text={row.domain || (row.name ? row.tenantId : "")} query={search} /> })}
        empty={<div className="empty-panel" role="status">No customers match. Change your search or clear the filters.</div>}
        details={row => <>
          {columns.slice(1).filter(column => column.key !== "open").map(column => <div key={column.key}><span>{column.label}</span>{column.text(row) || "—"}
            {column.key === "tenant" && <CopyValue label="Tenant ID" value={row.tenantId} />}
            {column.key === "domain" && row.domain && <CopyValue label="Domain" value={row.domain} />}
          </div>)}
          {!row.customerId && <p>{guidance}</p>}
        </>} actions={open} />}
  </div>
}

type AddProps = Props & { initial?: DiscoveredCustomer | null; close: () => void }

export function AddCustomer({ initial, close, preview, request = fetch, onAdded }: AddProps) {
  const [selection, select] = useState(initial)
  const [search, setSearch] = useState("")
  const list = useDiscovery(request, { search }, initial === undefined)
  const { page: data, error } = list
  const { surface, anchor, retry } = useRetryFocus<HTMLParagraphElement>(list)
  const more = selection === undefined && data?.nextCursor && !list.loading && !error ? list.more : undefined
  useEffect(() => {
    const end = anchor.current
    if (!more || !end) return
    const observer = new IntersectionObserver(entries => {
      if (entries.some(entry => entry.isIntersecting)) {
        observer.disconnect()
        more()
      }
    }, { root: end.closest("article"), rootMargin: "300px" })
    observer.observe(end)
    return () => observer.disconnect()
  }, [anchor, more])
  const address = (customerId: string) => buildLinks({ variant: "admin", roles: [], customerId, preview }).customer
  if (selection !== undefined) return <VerifyCustomer selection={selection} request={request} close={close}
    back={initial === undefined ? () => select(undefined) : close} added={customer => {
      close()
      if (onAdded) onAdded(customer)
      // A person who came from the setup list goes back to it from the new customer too.
      else window.location.assign(address(customer.id) + "&added=1" + (new URLSearchParams(window.location.search).get("from") === "overview" ? "&from=overview" : ""))
    }} />

  const rows = data?.items ?? []
  return <Drawer title="Add customer" close={close} footer={<Button variant="outline" onClick={close}>Cancel</Button>}>
    <section ref={surface} className="portal-page-stack">
      <p>Choose a customer from Partner Center. {guidance}</p>
      <SearchField label="Search Partner Center" placeholder="Name, domain or tenant ID" value={search} onChange={value => setSearch(value.slice(0, 256))} />
      {data && rows.length > 0 && <p role="status">{rows.length} of {data.total} customers loaded</p>}
      {rows.length > 0 && <ul className="customer-discovery" aria-label="Partner Center customers">
        {rows.map(row => <li key={row.id} className="customers-toggle-row">
          <span><strong>{row.name || row.domain || "Unnamed customer"}</strong>
            <span className="table-secondary-text">{row.domain}</span><span className="table-secondary-text">{row.tenantId}</span>
            {row.possibleDuplicate && <span>Possible duplicate. {row.duplicateReason} Check the tenant ID.</span>}
          </span>
          {row.customerId ? <a className="summary-link" href={address(row.customerId)} aria-label={`Already added ${row.name || row.domain || row.tenantId}`}>Already added</a>
            : <Button aria-label={`Select ${row.name || row.domain || row.tenantId}`} onClick={() => select(row)}>Select</Button>}
        </li>)}
      </ul>}
      <p ref={anchor} role="status" tabIndex={-1}>
        {list.loading ? "Loading Partner Center customers..." : error ? null
          : !data?.available ? "No customers found. Check your relationships in Partner Center."
          : !rows.length ? "No matches. Try another name, domain or tenant ID."
          : !data.nextCursor ? "End of results." : null}
      </p>
      {error && <div role="alert" className="notice-banner notice-banner-error">
        <p>{error}</p><Button variant="outline" disabled={list.waiting} onClick={() =>
          retry(rows.length ? `.customer-discovery > li:nth-child(${rows.length + 1}) :is(a, button)` : undefined)
        }>{list.waiting ? list.label : "Retry loading"}</Button>
      </div>}
      <div><Button variant="outline" onClick={() => select(null)}>Enter tenant ID manually</Button></div>
    </section>
  </Drawer>
}

function VerifyCustomer({ selection, request, close, back, added }: {
  selection: DiscoveredCustomer | null; request: typeof fetch; close: () => void; back: () => void; added: (customer: CustomerListItem) => void
}) {
  const [form, setForm] = useState<{ tenantId: string; name: string; licenseBilling?: boolean; azureBilling?: boolean }>({
    tenantId: selection?.tenantId ?? "", name: selection?.name ?? "",
  })
  const [verified, setVerified] = useState(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState("")
  const wait = useRetryWait()

  async function submit(event: React.FormEvent) {
    event.preventDefault()
    setBusy(true)
    setError("")
    try {
      if (verified) return added(await registerTenant(request, form))
      const response = await request("/api/v1/admin/customers/verify", {
        method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ tenantId: form.tenantId }),
      }).catch(() => null)
      const result = await response?.json().catch(() => null)
      const until = response && busyUntil(response, Date.now())
      if (until && result?.message) throw new Busy(result.message, until)
      if (!response?.ok || !result) throw new Error(result?.message || "Could not verify the tenant. Check the ID and try again.")
      setForm({ ...form, name: result.name?.trim() || form.name })
      setVerified(true)
    } catch (reason) {
      if (reason instanceof Busy) wait.set(reason.retryAt)
      setError((reason as Error).message)
    }
    finally { setBusy(false) }
  }

  const changed = verified || form.tenantId !== (selection?.tenantId ?? "") || form.name !== (selection?.name ?? "")
  return <Drawer title="Verify customer" busy={busy} dirty={changed} close={close} footer={<>
    <Button variant="outline" disabled={busy} onClick={back}>Back</Button>
    <Button variant="ghost" disabled={busy} onClick={close}>Cancel</Button>
    <Button type="submit" form="verify-customer" disabled={busy || wait.waiting}>{wait.waiting ? wait.label : verified ? busy ? "Adding customer..." : "Add customer" : busy ? "Verifying tenant..." : "Verify tenant"}</Button>
  </>}>
    <form id="verify-customer" onSubmit={submit}>
      <fieldset className="customers-create-fields" disabled={busy}>
        <label className="customer-field"><span className="field-label">Tenant ID</span>
          <input className="ui-input detail-mono" autoFocus required value={form.tenantId}
            onChange={event => { setVerified(false); setError(""); setForm({ tenantId: event.target.value, name: "" }) }} />
        </label>
        {(verified || form.name) && <label className="customer-field"><span className="field-label">Customer name</span>
          <input className="ui-input" required={verified} readOnly={!verified} value={form.name} onChange={event => setForm({ ...form, name: event.target.value })} />
        </label>}
        {selection?.possibleDuplicate && selection.tenantId === form.tenantId && <p>Possible duplicate. {selection.duplicateReason} Check the tenant ID before adding.</p>}
        <p className="field-helper-text">STYRIMP checks the Microsoft Entra tenant ID with Partner Center before adding it. {guidance}</p>
        {verified && <div>{(["licenseBilling", "azureBilling"] as const).map(key => <label key={key} className="customers-toggle-row">
          {moduleLabels[key === "licenseBilling" ? "costs" : "azure-costs"]}
          <input className="customers-switch" type="checkbox" role="switch" checked={!!form[key]}
            onChange={event => setForm({ ...form, [key]: event.target.checked })} />
        </label>)}</div>}
        {error && <p className="field-error-text" role="alert">{error}</p>}
      </fieldset>
    </form>
  </Drawer>
}
